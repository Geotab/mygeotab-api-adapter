using Microsoft.Extensions.Hosting;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.EntityPersisters;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Exceptions;
using MyGeotabAPIAdapter.Helpers;
using MyGeotabAPIAdapter.Logging;
using NLog;
using Polly;
using Polly.Wrap;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace MyGeotabAPIAdapter.Services
{
    /// <summary>
    /// A <see cref="BackgroundService"/> that handles tasks associated with maintenance of the Adapter database. 
    /// </summary>
    class DatabaseMaintenanceService2 : BackgroundService
    {
        string CurrentClassName { get => $"{GetType().Assembly.GetName().Name}.{GetType().Name} (v{GetType().Assembly.GetName().Version})"; }
        string DefaultErrorMessagePrefix { get => $"{CurrentClassName} process caught an exception"; }

        // Thresholds for database maintenance tasks. These are compared against columns returned by
        // vwStatsForLevel1DBMaintenance and vwStatsForLevel2DBMaintenance, so each one must be expressed in the
        // SAME UNIT as the column it is compared against. The two providers differ, deliberately:
        //   - the SQL Server views return PERCENTAGES (their expressions end in "* 100"), so every MSSQL_
        //     constant below is a percentage in the range 0..100 and is named "...Pct";
        //   - the PostgreSQL views return RATIOS (a plain division, no "* 100"), so every PG_ constant below
        //     is a ratio in the range 0..1 and is named "...Ratio".
        // Getting this wrong is silent in both directions - the view offers a candidate the service declines,
        // or the reverse - and it has happened: the statistics threshold below held 0.1, and the whole-index
        // rebuild threshold below was named "...HighFragPartitionRatio" and held 0.5. Both read as 10% and
        // 50%, both were compared against percentage columns, and so both acted at 0.1% and 0.5%.
        const double MSSQL_UpdateStatisticsThreshold_PctModsSinceLastStatsUpdate = 10;
        const double MSSQL_ReorganizeThreshold_FragmentationPct = 10;
        const double MSSQL_ReindexThreshold_FragmentationPct = 30;
        const double MSSQL_ReindexByTableThreshold_HighFragPartitionPct = 50;
        const double PG_VacuumThreshold_DeadTupleRatio = 0.2;
        const int PG_VacuumThreshold_DeadTuplesCount = 1000;
        const double PG_AnalyzeThreshold_ModsSinceLastAnalyzeRatio = 0.1;
        internal const double PG_ReindexThreshold_BloatRatio = 0.3;
        internal const int PG_ReindexThreshold_IndexSizeBytes = 1000;
        const int WaitTimeoutMinutesForPausingOtherServices = 5;

        /// <summary>
        /// With the batch manifest switched on, the most minutes the periodic partition run waits for the Cloud Analytics Publisher to acknowledge its request. Past it, the run goes ahead without the publisher once the adapter's own services have paused; it waits for those at most <see cref="ServicesWaitLimitMinutesForPartitionRun"/>, which is longer, so that this cap takes effect first. The publisher says within a minute if it can't acknowledge, so this only bounds a publisher that keeps its heartbeat but never acknowledges.
        /// </summary>
        const int PublisherWaitCapMinutesForPartitionRun = 10;

        /// <summary>
        /// The most minutes the periodic partition run waits for the adapter's other services to pause. Past it, the run is recorded as failed, the services that did pause are released, and the run is attempted again <see cref="DatabasePartitioningSchedule.RetryDelayMinutesAfterFailure"/> minutes later, as after any other failed periodic run - until the partitions are about to run out, when the adapter stops (see <see cref="ThrowIfPartitionsNearlyExhausted"/>). The run used to wait without limit, so one service that never paused - one stuck retrying a call, say - kept every service that did pause held for as long as it stayed stuck. Longer than <see cref="PublisherWaitCapMinutesForPartitionRun"/>, so that the cap on the publisher takes effect first. The partition run at startup pauses nothing, so this doesn't apply to it.
        /// </summary>
        const int ServicesWaitLimitMinutesForPartitionRun = 15;

        /// <summary>
        /// How many times a Level 1 or Level 2 statement, a read of either maintenance view, or the periodic run of the
        /// partition function, is retried after a transient failure - a deadlock, a failure to open a connection, or a
        /// connection lost part-way through a statement. A TIMEOUT is not retried at all, and on
        /// PostgreSQL that includes a statement stopped by a lock_timeout or statement_timeout set for the adapter's login
        /// or database. (Not retried, a timeout in Level 1 still fails only its table: see below.)
        /// <para>
        /// The transaction retry policy used everywhere else in this service retries a timeout a million times, and each
        /// repository call beneath it ten more times with a longer command timeout on each attempt. That is right for a
        /// short statement that a transient condition will release. An index rebuild or a statistics update that times
        /// out is not that: it needs more time than it was given, and every retry starts its work again from the
        /// beginning. Level 2 and the periodic partition run happen while the other services are paused, so those
        /// retries held them paused - indefinitely at first, and still for up to about 26 hours per statement once this
        /// layer's retries were bounded. So each of these statements - in the partition run on PostgreSQL, each call of the
        /// partition function - is instead given ONE attempt at the longest command timeout any attempt could have,
        /// <see cref="DatabaseResilienceHelper.MaxTimeoutSeconds"/> (see the repositories built in the constructor), and a
        /// timeout ends its run - except in Level 1, see below. Once a run has failed, the next attempt waits for the
        /// configured interval - or, for the partition run, for
        /// <see cref="DatabasePartitioningSchedule.RetryDelayMinutesAfterFailure"/> minutes. The partition run at
        /// startup is the exception: see <see cref="PartitionDatabaseIfNeededAsync"/>.
        /// </para>
        /// <para>
        /// In Level 2, a failure of one index's statement no longer ends the run (see
        /// <see cref="TryLevel2IndexOperationAsync"/>): once these retries are exhausted, a statement the database refused - a
        /// deadlock that keeps recurring among them - is logged and counted, and the run goes on to the next index. A lock
        /// timeout passes over the rest of its table for the run, and a second lock timeout in the same run ends it. What
        /// still ends a Level 2 run is what
        /// <see cref="DatabaseResilienceHelper.ClassifyMaintenanceStatementFailure(Exception)"/> calls run-ending: a stop, a
        /// connection lost or not opened, a database-wide error, a timeout other than a lock timeout, and an exception that
        /// isn't the database's.
        /// </para>
        /// <para>
        /// Level 1 is handled the same way, one table at a time (see <see cref="TryLevel1TableOperationAsync"/>): a statement
        /// the database refused for one table is logged and counted, and the run goes on to the next table; a lock timeout
        /// fails its table, and a second lock timeout in the same run ends it. Unlike Level 2, a statement that times out -
        /// a statement_timeout or transaction_timeout set for the adapter's login or database, a cancel of the statement, or
        /// the command timeout - fails only its table too, until the statements that timed out in the run have taken
        /// <see cref="Level1TimeoutBudget"/> between them (<see cref="DatabaseResilienceHelper.ClassifyLevel1TableStatementFailure(Exception)"/>).
        /// Everything else that ends a Level 2 run ends a Level 1 run. The partition run is unchanged: any failure that
        /// outlasts these retries ends the run.
        /// </para>
        /// </summary>
        const int MaxMaintenanceStatementRetries = 3;

        /// <summary>
        /// The most time that the statements which time out in one Level 1 run may take between them: two hours, twice
        /// <see cref="DatabaseResilienceHelper.MaxTimeoutSeconds"/>. A timeout that brings their total to this or more ends
        /// the run, which is then recorded as failed; until then, each timeout fails only its table (see
        /// <see cref="TryLevel1TableOperationAsync"/>). What counts is the time the timed-out statement's call took, retries
        /// included (a deadlock, a lost connection or a failure to open a connection before the attempt that timed out): the
        /// time lost on that table. A statement before it that succeeded, such as the VACUUM before a table's ANALYZE, doesn't
        /// count.
        /// <para>
        /// A limit on time rather than a count, so that it fits both kinds of timeout. At the adapter's own command timeout
        /// of an hour, normally the first timeout fails its table and the second ends the run, as with lock timeouts (retries
        /// before a timeout count too, so the end can come sooner): a database where every statement blocks costs about
        /// two hours, not an hour for every table. At a statement_timeout of a minute set for the adapter's login,
        /// shorter than several large tables' maintenance, about 120 tables can time out before the run ends, so the tables
        /// after them are still maintained; ending the run at the second timeout would leave them unmaintained on every run.
        /// </para>
        /// <para>
        /// Level 1 holds nothing paused, and partition maintenance is not at risk - it runs before Level 1 in the iteration,
        /// with days in hand. What a long Level 1 run costs is that Level 2, which follows it in the iteration, is checked
        /// against its nightly maintenance window only once Level 1 is done, and that the timed-out work is repeated: a run
        /// that the limit didn't end is recorded as successful, so the next is due the configured interval after its start.
        /// </para>
        /// </summary>
        static readonly TimeSpan Level1TimeoutBudget = TimeSpan.FromSeconds(2 * DatabaseResilienceHelper.MaxTimeoutSeconds);

        /// <summary>
        /// The most partitions one call of the PostgreSQL partition function creates. It matches the function's own default for its MaxPartitionsToCreate argument, and is passed explicitly all the same: a database whose scripts were run up to an earlier version may still hold the old two-argument function beside the new one, and PostgreSQL then refuses a call giving two arguments as ambiguous, whereas a call giving three can only mean the new one. See <see cref="PartitionDatabaseIfNeededAsync"/>.
        /// </summary>
        const int PG_MaxPartitionsToCreatePerCall = 180;

        /// <summary>
        /// The default of <see cref="MaxPartitionFunctionCallsPerRun"/>.
        /// </summary>
        const int DefaultMaxPartitionFunctionCallsPerRun = 10000;

        bool initialPartitioningOnStartupCompleted = false;

        /// <summary>
        /// When the latest successful partition run started. The run at startup always sets it, since a failed run at startup stops the adapter. See <see cref="ThrowIfPartitionsNearlyExhausted"/>.
        /// </summary>
        DateTime? latestSuccessfulPartitionRunStartTimeUtc;

        /// <summary>
        /// When this service last checked for Cloud Analytics Publisher batch manifest rows to purge. See <see cref="PurgeExpiredManifestRowsIfDueAsync"/>.
        /// </summary>
        DateTime? lastManifestPurgeCheckUtc;

        /// <summary>
        /// How long Level 2 waits for the other services, and the Cloud Analytics Publisher, to pause, and the partition run at startup for the publisher: <see cref="WaitTimeoutMinutesForPausingOtherServices"/>. Only tests change it.
        /// </summary>
        internal TimeSpan WaitTimeoutForPausingOtherServices { get; set; } = TimeSpan.FromMinutes(WaitTimeoutMinutesForPausingOtherServices);

        /// <summary>
        /// How long the periodic partition run waits for the Cloud Analytics Publisher: <see cref="PublisherWaitCapMinutesForPartitionRun"/>. Only tests change it.
        /// </summary>
        internal TimeSpan PublisherWaitCapForPartitionRun { get; set; } = TimeSpan.FromMinutes(PublisherWaitCapMinutesForPartitionRun);

        /// <summary>
        /// How long the periodic partition run waits for the other services to pause: <see cref="ServicesWaitLimitMinutesForPartitionRun"/>. Only tests change it.
        /// </summary>
        internal TimeSpan ServicesWaitLimitForPartitionRun { get; set; } = TimeSpan.FromMinutes(ServicesWaitLimitMinutesForPartitionRun);

        /// <summary>
        /// How often a maintenance run's wait checks whether the other services, and the Cloud Analytics Publisher, have paused. Only tests change it.
        /// </summary>
        internal TimeSpan PauseCheckInterval { get; set; } = TimeSpan.FromSeconds(5);

        /// <summary>
        /// How often a maintenance run refreshes its request that the Cloud Analytics Publisher pause, from the request to the release. Only tests change it.
        /// </summary>
        internal TimeSpan PublisherRequestRefreshInterval { get; set; } = TimeSpan.FromSeconds(60);

        /// <summary>
        /// The most calls of the PostgreSQL partition function one partition run makes: <see cref="DefaultMaxPartitionFunctionCallsPerRun"/>. Each call creates at least one period's partitions - the function raises an error rather than report that more remain when it created none - so only a broken function could keep a run calling this long; the run then fails rather than call it forever. Only tests change it.
        /// </summary>
        internal int MaxPartitionFunctionCallsPerRun { get; set; } = DefaultMaxPartitionFunctionCallsPerRun;

        /// <summary>
        /// The clock that times each Level 1 statement, to count the time that statements which time out take against
        /// <see cref="Level1TimeoutBudget"/>: its timestamps are monotonic, so a change of the system clock can't move them.
        /// Only tests change it.
        /// </summary>
        internal TimeProvider Level1TimeProvider { get; set; } = TimeProvider.System;

        int serviceExecutionIntervalMinutes = 5;

        // Polly-related items:
        readonly AsyncPolicyWrap asyncRetryPolicyForDatabaseTransactions;
        readonly AsyncPolicyWrap asyncRetryPolicyForMaintenanceStatements;

        readonly IBaseRepository<DbDBMaintenanceLog2> dbDBMaintenanceLog2Repo;
        readonly IBaseRepository<DbDBMaintenanceLog2> maintenanceStatementRepo;
        readonly IBaseRepository<DbDBPartitionInfo2> dbDBPartitionInfo2Repo;
        readonly IBaseRepository<DbPartitionFunctionResult> partitionFunctionRepo;
        readonly IBaseRepository<DbPartitionFunctionResult> partitionFunctionMaintenanceStatementRepo;
        readonly IBaseRepository<DbvwStatForLevel1DBMaintenance_MSSQL> dbvwStatForLevel1DBMaintenance_MSSQLRepo;
        readonly IBaseRepository<DbvwStatForLevel2DBMaintenance_MSSQL> dbvwStatForLevel2DBMaintenance_MSSQLRepo;
        readonly IBaseRepository<DbvwStatForLevel1DBMaintenance_PG> dbvwStatForLevel1DBMaintenance_PGRepo;
        readonly IBaseRepository<DbvwStatForLevel2DBMaintenance_PG> dbvwStatForLevel2DBMaintenance_PGRepo;

        readonly IAdapterConfiguration adapterConfiguration;
        readonly IAdapterStopTokens adapterStopTokens;
        readonly IAdapterEnvironment<DbOServiceTracking2> adapterEnvironment;
        readonly IAdapterDatabaseObjectNames adapterDatabaseObjectNames;
        readonly IBackgroundServiceAwaiter<DatabaseMaintenanceService2> awaiter;
        readonly IDateTimeHelper dateTimeHelper;
        readonly IExceptionHelper exceptionHelper;
        readonly IGenericEntityPersister<DbDBMaintenanceLog2> dbDBMaintenanceLog2Persister;
        readonly IServiceTracker<DbOServiceTracking2> serviceTracker;
        readonly IStateMachine2<DbMyGeotabVersionInfo2> stateMachine;
        readonly IStringHelper stringHelper;

        readonly Logger logger = LogManager.GetCurrentClassLogger();
        readonly IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> adapterContext;
        readonly IGcapWriterStatusReporter gcapWriterStatusReporter;
        readonly IGcapManifestPurger gcapManifestPurger;
        readonly IGcapMaintenanceRequestStore gcapMaintenanceRequestStore;

        /// <summary>
        /// The <see cref="DbDBPartitionInfo2"/> record that contains the initial partitioning information for the database.
        /// </summary>
        public DbDBPartitionInfo2 CurrentDbDBPartitionInfo2 { get; private set; }

        /// <summary>
        /// The latest <see cref="DbDBMaintenanceLog2"/> record for <see cref="DBMaintenanceType.Level1"/> maintenance.
        /// </summary>
        public DbDBMaintenanceLog2 LatestLevel1DbDBMaintenanceLog2 { get; private set; }

        /// <summary>
        /// The latest <see cref="DbDBMaintenanceLog2"/> record for <see cref="DBMaintenanceType.Level2"/> maintenance.
        /// </summary>
        public DbDBMaintenanceLog2 LatestLevel2DbDBMaintenanceLog2 { get; private set; }

        /// <summary>
        /// The latest <see cref="DbDBMaintenanceLog2"/> record for <see cref="DBMaintenanceType.Partition"/> maintenance.
        /// </summary>
        public DbDBMaintenanceLog2 LatestPartitionDbDBMaintenanceLog2 { get; private set; }

        /// <summary>
        /// The interval (in minutes) at which this service executes. On each interval, database partitioning, Level 1 and/or Level 2 database maintenance are performed if their respective intervals (configured via appsettings.json) have elapsed.
        /// </summary>
        public int ServiceExecutionIntervalMinutes { get => serviceExecutionIntervalMinutes; private set => serviceExecutionIntervalMinutes = value; }

        /// <summary>
        /// Initializes a new instance of the <see cref="DatabaseMaintenanceService2"/> class.
        /// </summary>
        public DatabaseMaintenanceService2(IAdapterConfiguration adapterConfiguration, IAdapterEnvironment<DbOServiceTracking2> adapterEnvironment, IAdapterDatabaseObjectNames adapterDatabaseObjectNames, IBackgroundServiceAwaiter<DatabaseMaintenanceService2> awaiter, IDateTimeHelper dateTimeHelper, IExceptionHelper exceptionHelper, IGenericEntityPersister<DbDBMaintenanceLog2> dbDBMaintenanceLog2Persister, IServiceTracker<DbOServiceTracking2> serviceTracker, IStateMachine2<DbMyGeotabVersionInfo2> stateMachine, IStringHelper stringHelper, IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> adapterContext, IGcapWriterStatusReporter gcapWriterStatusReporter, IGcapManifestPurger gcapManifestPurger, IGcapMaintenanceRequestStore gcapMaintenanceRequestStore, IAdapterStopTokens adapterStopTokens)
        {
            ArgumentNullException.ThrowIfNull(adapterStopTokens);
            this.adapterStopTokens = adapterStopTokens;
            this.adapterConfiguration = adapterConfiguration;
            this.adapterEnvironment = adapterEnvironment;
            this.adapterDatabaseObjectNames = adapterDatabaseObjectNames;
            this.awaiter = awaiter;
            this.dateTimeHelper = dateTimeHelper;
            this.exceptionHelper = exceptionHelper;
            this.dbDBMaintenanceLog2Persister = dbDBMaintenanceLog2Persister;
            this.serviceTracker = serviceTracker;
            this.stateMachine = stateMachine;
            this.stringHelper = stringHelper;

            dbDBMaintenanceLog2Repo = new BaseRepository<DbDBMaintenanceLog2>(adapterContext);
            dbDBPartitionInfo2Repo = new BaseRepository<DbDBPartitionInfo2>(adapterContext);
            // The calls of the PostgreSQL partition function in the partition run at startup, which reads their results - see PartitionDatabaseIfNeededAsync.
            partitionFunctionRepo = new BaseRepository<DbPartitionFunctionResult>(adapterContext);

            // The maintenance statements and the maintenance view reads get ONE attempt each, at the longest command timeout any attempt can have - see MaxMaintenanceStatementRetries.
            maintenanceStatementRepo = new BaseRepository<DbDBMaintenanceLog2>(adapterContext, DatabaseResilienceHelper.MaxTimeoutSeconds);
            // The same, for the calls of the PostgreSQL partition function in the periodic partition run.
            partitionFunctionMaintenanceStatementRepo = new BaseRepository<DbPartitionFunctionResult>(adapterContext, DatabaseResilienceHelper.MaxTimeoutSeconds);
            dbvwStatForLevel1DBMaintenance_PGRepo = new BaseRepository<DbvwStatForLevel1DBMaintenance_PG>(adapterContext, DatabaseResilienceHelper.MaxTimeoutSeconds);
            dbvwStatForLevel2DBMaintenance_PGRepo = new BaseRepository<DbvwStatForLevel2DBMaintenance_PG>(adapterContext, DatabaseResilienceHelper.MaxTimeoutSeconds);
            dbvwStatForLevel1DBMaintenance_MSSQLRepo = new BaseRepository<DbvwStatForLevel1DBMaintenance_MSSQL>(adapterContext, DatabaseResilienceHelper.MaxTimeoutSeconds);
            dbvwStatForLevel2DBMaintenance_MSSQLRepo = new BaseRepository<DbvwStatForLevel2DBMaintenance_MSSQL>(adapterContext, DatabaseResilienceHelper.MaxTimeoutSeconds);

            this.adapterContext = adapterContext;
            this.gcapWriterStatusReporter = gcapWriterStatusReporter;
            this.gcapManifestPurger = gcapManifestPurger;
            this.gcapMaintenanceRequestStore = gcapMaintenanceRequestStore;
            logger.Debug($"{nameof(AdapterDatabaseUnitOfWorkContext)} [Id: {adapterContext.Id}] associated with {CurrentClassName}.");

            // Setup a database transaction retry policy, and a bounded one that does not retry a timeout for the maintenance work.
            asyncRetryPolicyForDatabaseTransactions = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(logger);
            asyncRetryPolicyForMaintenanceStatements = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(logger, MaxMaintenanceStatementRetries, retryTimeouts: false);
        }

        /// <summary>
        /// Executes a ANALYZE command on the PostgreSQL table identified in the <paramref name="dbvwStatForLevel1DBMaintenance_PG"/>.
        /// </summary>
        /// <param name="dbvwStatForLevel1DBMaintenance_PG">The <see cref="DbvwStatForLevel1DBMaintenance_PG"/> from which the <see cref="DbvwStatForLevel1DBMaintenance_PG.SchemaName"/> and <see cref="DbvwStatForLevel1DBMaintenance_PG.TableName"/> will be used when generating the ANALYZE SQL statement.</param>
        /// <param name="methodCancellationTokenSource">The <see cref="CancellationTokenSource"/>.</param>
        /// <param name="stopToken">The service's stop token: it ends the statement's retries when the adapter stops. The database commands keep <paramref name="methodCancellationTokenSource"/>.</param>
        /// <returns></returns>
        /// <exception cref="Exception"></exception>
        public async Task AnalyzePostgresTableAsync(DbvwStatForLevel1DBMaintenance_PG dbvwStatForLevel1DBMaintenance_PG, CancellationTokenSource methodCancellationTokenSource, CancellationToken stopToken)
        {
            CancellationToken methodCancellationToken = methodCancellationTokenSource.Token;

            // Ensure that the provider type is PostgreSQL.
            if (adapterContext.ProviderType != ConnectionInfo.DataAccessProviderType.PostgreSQL)
            {
                throw new Exception($"The provider type '{adapterContext.ProviderType}' is not supported.");
            }

            // Validate identifiers for the schema and table names.
            if (!stringHelper.IsValidIdentifierForDatabaseObject(dbvwStatForLevel1DBMaintenance_PG.SchemaName) || !stringHelper.IsValidIdentifierForDatabaseObject(dbvwStatForLevel1DBMaintenance_PG.TableName))
            {
                throw new Exception($"The schema name '{dbvwStatForLevel1DBMaintenance_PG.SchemaName}' and/or table name '{dbvwStatForLevel1DBMaintenance_PG.TableName}' are not valid identifiers for a database object.");
            }

            // Build the SQL statement.
            var sql = $"ANALYZE \"{dbvwStatForLevel1DBMaintenance_PG.SchemaName}\".\"{dbvwStatForLevel1DBMaintenance_PG.TableName}\";";

            // Execute the function.
            var startTimeUtc = DateTime.UtcNow;
            await asyncRetryPolicyForMaintenanceStatements.ExecuteAsync(async (pollyContext, _) =>
            {
                try
                {
                    await maintenanceStatementRepo.ExecuteAsync(sql, null, methodCancellationTokenSource, true, adapterContext);
                }
                catch (Exception ex) when (!AdapterStopTokens.IsStop(ex, stopToken, adapterStopTokens))
                {
                    exceptionHelper.LogException(ex, NLogLogLevelName.Error, DefaultErrorMessagePrefix);
                    throw;
                }
            }, new Context(), stopToken);
            var duration = DateTime.UtcNow - startTimeUtc;

            logger.Info($"Analyzed table {dbvwStatForLevel1DBMaintenance_PG.SchemaName}.{dbvwStatForLevel1DBMaintenance_PG.TableName} in {duration.TotalSeconds} seconds.");

            methodCancellationToken.ThrowIfCancellationRequested();
        }

        /// <summary>
        /// Iteratively executes the business logic until the service is stopped.
        /// </summary>
        /// <param name="stoppingToken"></param>
        /// <returns></returns>
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            // The adapter's shared stop signal ends this service's waits and retries as soon as the adapter begins to stop,
            // whichever service the host stops first (see IAdapterStopTokens). The linked token goes to the waits, the loop and
            // the retry policies only: a database command already running keeps its own token and is left to finish. A stop's
            // cancellation passes the catches in the policies' actions unlogged and is rethrown below as itself, not as a failure.
            using var stopTokenSource = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, adapterStopTokens.Stopping);
            var stopToken = stopTokenSource.Token;

            MethodBase methodBase = MethodBase.GetCurrentMethod();

            var delayTimeSpan = TimeSpan.FromMinutes(ServiceExecutionIntervalMinutes);

            while (!stopToken.IsCancellationRequested)
            {
                // Wait if necessary.
                var prerequisiteServices = new List<AdapterService> { };
                await awaiter.WaitForPrerequisiteServicesIfNeededAsync(prerequisiteServices, stopToken);
                await awaiter.WaitForConnectivityRestorationIfNeededAsync(stopToken);

                // The awaiter's waits return at a stop without throwing: start no iteration after one.
                stopToken.ThrowIfCancellationRequested();

                try
                {
                    logger.Trace($"Started iteration of {methodBase.ReflectedType.Name}.{methodBase.Name}");

                    using (var cancellationTokenSource = new CancellationTokenSource())
                    {
                        var dbOServiceTracking = await serviceTracker.GetDatabaseMaintenanceService2InfoAsync();
                        var dbDBMaintenanceLog2sToPersist = new List<DbDBMaintenanceLog2>();

                        if (initialPartitioningOnStartupCompleted == false)
                        {
                            // Execute database partition maintenance if needed.
                            var dbDBMaintenanceLog2ToPersist = await PartitionDatabaseIfNeededAsync(cancellationTokenSource, stopToken);
                            if (dbDBMaintenanceLog2ToPersist != null)
                            {
                                dbDBMaintenanceLog2sToPersist.Add(dbDBMaintenanceLog2ToPersist);
                            }
                        }
                        else 
                        {
                            // Execute database partition maintenance if needed.
                            var dbDBMaintenanceLog2ToPersist = await PartitionDatabaseIfNeededAsync(cancellationTokenSource, stopToken);
                            if (dbDBMaintenanceLog2ToPersist != null)
                            {
                                dbDBMaintenanceLog2sToPersist.Add(dbDBMaintenanceLog2ToPersist);
                            }

                            // Stop, as a failed run at startup does, if partition maintenance has gone without a success for so long that its partitions are about to run out.
                            ThrowIfPartitionsNearlyExhausted();

                            // Execute Level 1 database maintenance if needed.
                            dbDBMaintenanceLog2ToPersist = await ExecuteLevel1DatabaseMaintenanceIfNeededAsync(cancellationTokenSource, stopToken);
                            if (dbDBMaintenanceLog2ToPersist != null)
                            {
                                dbDBMaintenanceLog2sToPersist.Add(dbDBMaintenanceLog2ToPersist);
                            }

                            // Execute Level 2 database maintenance if needed.
                            dbDBMaintenanceLog2ToPersist = await ExecuteLevel2DatabaseMaintenanceIfNeededAsync(cancellationTokenSource, stopToken);
                            if (dbDBMaintenanceLog2ToPersist != null)
                            {
                                dbDBMaintenanceLog2sToPersist.Add(dbDBMaintenanceLog2ToPersist);
                            }

                            // Cloud Analytics Publisher batch manifest: with the switch on, at most once an hour and outside the maintenance pause, purge the manifest rows
                            // that nothing has consumed for ManifestMaxAgeDays, recording what they covered so that the publisher can repair the gap.
                            await PurgeExpiredManifestRowsIfDueAsync(cancellationTokenSource.Token);
                        }

                        // Persist changes to database.
                        await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async (pollyContext, _) =>
                        {
                            using (var adapterUOW = adapterContext.CreateUnitOfWork(Databases.AdapterDatabase))
                            {
                                try
                                {
                                    // DbDBMaintenanceLog2.
                                    await dbDBMaintenanceLog2Persister.PersistEntitiesToDatabaseAsync(adapterContext, dbDBMaintenanceLog2sToPersist, cancellationTokenSource, Logging.LogLevel.Info);

                                    // DbOServiceTracking2:
                                    // The OServiceTracking record for this service needs to be updated to show that the service is operating.
                                    await serviceTracker.UpdateDbOServiceTrackingRecordAsync(adapterContext, AdapterService.DatabaseMaintenanceService2, DateTime.UtcNow);

                                    // Commit transactions:
                                    await adapterUOW.CommitAsync();
                                }
                                catch (Exception ex) when (!AdapterStopTokens.IsStop(ex, stopToken, adapterStopTokens))
                                {
                                    exceptionHelper.LogException(ex, NLogLogLevelName.Error, DefaultErrorMessagePrefix);
                                    await adapterUOW.RollBackAsync();
                                    throw;
                                }
                            }
                        }, new Context(), stopToken);

                        // If any DB maintenance was actually done during the current iteration, get the latest DBMaintenanceLog2 records.
                        if (dbDBMaintenanceLog2sToPersist.Count != 0)
                        { 
                            await GetLatestDBMaintenanceLogsByTypeAsync(stopToken);
                        }
                    }

                    logger.Trace($"Completed iteration of {methodBase.ReflectedType.Name}.{methodBase.Name}");
                }
                catch (OperationCanceledException ex) when (AdapterStopTokens.IsStop(ex, stopToken, adapterStopTokens))
                {
                    // The adapter is stopping: not a failure, so the cancellation is rethrown as itself and the service ends cancelled.
                    logger.Warn($"{CurrentClassName} process cancelled.");
                    throw;
                }
                catch (OperationCanceledException)
                {
                    string errorMessage = $"{CurrentClassName} process cancelled.";
                    logger.Warn(errorMessage);
                    throw new Exception(errorMessage);
                }
                catch (AdapterDatabaseConnectionException databaseConnectionException)
                {
                    exceptionHelper.LogException(databaseConnectionException, NLogLogLevelName.Error, DefaultErrorMessagePrefix);
                    stateMachine.HandleException(databaseConnectionException, NLogLogLevelName.Error);
                }
                catch (MyGeotabConnectionException myGeotabConnectionException)
                {
                    exceptionHelper.LogException(myGeotabConnectionException, NLogLogLevelName.Error, DefaultErrorMessagePrefix);
                    stateMachine.HandleException(myGeotabConnectionException, NLogLogLevelName.Error);

                }
                catch (Exception ex)
                {
                    exceptionHelper.LogException(ex, NLogLogLevelName.Fatal, DefaultErrorMessagePrefix);
                    stateMachine.HandleException(ex, NLogLogLevelName.Fatal);
                }

                // Add a delay equivalent to the configured interval.
                await awaiter.WaitForConfiguredIntervalAsync(delayTimeSpan, DelayIntervalType.Wait, stopToken);
            }
        }

        /// <summary>
        /// Executes Level 1 database maintenance if it has never been run or if the interval since it was last run has elapsed.
        /// <para>
        /// A failure is logged, returned as a record whose Success is false, and does NOT stop the iteration: Level 2
        /// still follows, and every record the iteration produced is still persisted. The failure record ends the run,
        /// so the next attempt waits for the configured interval - measured from the failed run's end, where a successful
        /// run's is measured from its start (see <see cref="DatabaseMaintenanceLevelSchedule"/>). Nothing used to
        /// catch a failure here. It reached the service's last-resort handler, which logs at Fatal, and Fatal kills the
        /// process. A stop (an <see cref="OperationCanceledException"/>) and an <see cref="AdapterDatabaseConnectionException"/>
        /// are not failures of the run: they pass through unrecorded, to the iteration's handlers.
        /// </para>
        /// <para>
        /// A failure of one table's statement is not a failure of the run (see <see cref="TryLevel1TableOperationAsync"/>): it
        /// is logged and counted, and the run goes on. A run that visited every candidate is recorded as successful even when
        /// some of its tables failed - as one that skipped a table with an odd name is - and its completion line is then a
        /// warning that counts them. Nothing but the interval check reads a Level 1 record, so recording such a run as failed
        /// would not get the table fixed, and would change only the spacing of the next run, which after a failed run is
        /// measured from its end. Level 2 records a run with failed index operations the same way.
        /// </para>
        /// </summary>
        /// <param name="methodCancellationTokenSource">The <see cref="CancellationTokenSource"/>.</param>
        /// <param name="stopToken">The service's stop token: it ends the run's retries and its loops when the adapter stops. The database commands keep <paramref name="methodCancellationTokenSource"/>.</param>
        /// <returns></returns>
        internal async Task<DbDBMaintenanceLog2> ExecuteLevel1DatabaseMaintenanceIfNeededAsync(CancellationTokenSource methodCancellationTokenSource, CancellationToken stopToken)
        {
            CancellationToken methodCancellationToken = methodCancellationTokenSource.Token;

            DbDBMaintenanceLog2 dbDBMaintenanceLog2 = null;

            // Execute Level 1 maintenance if it is enabled and the interval since the last run has elapsed.
            if (adapterConfiguration.EnableLevel1DatabaseMaintenance == true && DatabaseMaintenanceLevelSchedule.IsDue(LatestLevel1DbDBMaintenanceLog2, adapterConfiguration.Level1DatabaseMaintenanceIntervalMinutes, DateTime.UtcNow))
            {
                logger.Info($"Starting Level 1 database maintenance.");

                var startTimeUtc = DateTime.UtcNow;
                Level1RunOutcome level1RunOutcome;

                try
                {
                    // Level 1 maintenance steps differ between database types.
                    switch (adapterContext.ProviderType)
                    {
                        // Postgres:
                        case ConnectionInfo.DataAccessProviderType.PostgreSQL:
                            level1RunOutcome = await ExecuteLevel1DatabaseMaintenance_PG_Async(methodCancellationTokenSource, stopToken);
                            break;
                        // SQL Server:
                        case ConnectionInfo.DataAccessProviderType.SQLServer:
                            level1RunOutcome = await ExecuteLevel1DatabaseMaintenance_MSSQL_Async(methodCancellationTokenSource, stopToken);
                            break;
                        default:
                            throw new Exception($"The provider type '{adapterContext.ProviderType}' is not supported.");
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException && ex is not AdapterDatabaseConnectionException)
                {
                    exceptionHelper.LogException(ex, NLogLogLevelName.Error, $"{CurrentClassName} Level 1 database maintenance failed. The rest of this iteration continues, and Level 1 will not be attempted again for {adapterConfiguration.Level1DatabaseMaintenanceIntervalMinutes} minute(s)");

                    // Record the failed run. Its EndTimeUtc is what lets the interval gate above space the next attempt.
                    var failedRunEndTimeUtc = DateTime.UtcNow;
                    return new DbDBMaintenanceLog2
                    {
                        DatabaseWriteOperationType = Common.DatabaseWriteOperationType.Insert,
                        MaintenanceTypeId = (short)DBMaintenanceType.Level1.Id,
                        StartTimeUtc = startTimeUtc,
                        EndTimeUtc = failedRunEndTimeUtc,
                        Success = false,
                        RecordLastChangedUtc = failedRunEndTimeUtc
                    };
                }

                var endTimeUtc = DateTime.UtcNow;
                var duration = endTimeUtc - startTimeUtc;
                var skippedTableCount = level1RunOutcome.SkippedTableCount;
                var skippedTablesNote = skippedTableCount > 0 ? $". {skippedTableCount} table(s) skipped because their names can't safely be placed in a maintenance statement; see the warnings above." : "";
                if (level1RunOutcome.FailedTableCount == 0)
                {
                    logger.Info($"Level 1 database maintenance completed successfully. Duration: {duration}{skippedTablesNote}");
                }
                else
                {
                    // Still a successful run (see the summary above): the warning, with an Error line for each failed table, is what says that tables went unmaintained.
                    logger.Warn($"Level 1 database maintenance completed with {level1RunOutcome.FailedTableCount} table(s) failed; see the errors above. The run is recorded as successful, and the failed tables will be attempted again in the next run. Duration: {duration}{skippedTablesNote}");
                }

                // Create a new DbDBMaintenanceLog2 record for the Level 1 maintenance.
                dbDBMaintenanceLog2 = new DbDBMaintenanceLog2
                {
                    DatabaseWriteOperationType = Common.DatabaseWriteOperationType.Insert,
                    MaintenanceTypeId = (short)DBMaintenanceType.Level1.Id,
                    StartTimeUtc = startTimeUtc,
                    EndTimeUtc = endTimeUtc,
                    Success = true,
                    RecordLastChangedUtc = DateTime.UtcNow
                };

                methodCancellationToken.ThrowIfCancellationRequested();
            }
            return dbDBMaintenanceLog2;
        }

        /// <summary>
        /// Executes Level 1 database maintenance (SQL Server version). A table whose UPDATE STATISTICS fails without ending the
        /// run is counted, and the run goes on to the next table: see <see cref="TryLevel1TableOperationAsync"/>.
        /// </summary>
        /// <param name="methodCancellationTokenSource">The <see cref="CancellationTokenSource"/>.</param>
        /// <param name="stopToken">The service's stop token: it ends the run's retries and its loop when the adapter stops. The database commands keep <paramref name="methodCancellationTokenSource"/>.</param>
        /// <returns>What the run did (<see cref="Level1RunOutcome"/>): the number of tables needing maintenance that were skipped because a name can't safely be placed in a maintenance statement (see <see cref="IsMaintainableObject"/>), and the number of tables whose maintenance failed.</returns>
        async Task<Level1RunOutcome> ExecuteLevel1DatabaseMaintenance_MSSQL_Async(CancellationTokenSource methodCancellationTokenSource, CancellationToken stopToken)
        {
            var skippedTableCount = 0;
            var failures = new Level1FailureTracker();

            // Get a list of tables for which statistics should be recalculated.
            var dbvwStatForLevel1DBMaintenance_MSSQLs = await ReadMaintenanceViewAsync(dbvwStatForLevel1DBMaintenance_MSSQLRepo, methodCancellationTokenSource, stopToken);

            if (dbvwStatForLevel1DBMaintenance_MSSQLs.Count != 0)
            {
                logger.Info($"Found {dbvwStatForLevel1DBMaintenance_MSSQLs.Count} tables that may need Level 1 maintenance.");
                logger.Info($"> Statistics will be updated on tables where the percentage of modifications since last statistics update exceeds {MSSQL_UpdateStatisticsThreshold_PctModsSinceLastStatsUpdate}%.");

                // Perform the necessary Level 1 maintanance steps for each table in need.
                foreach (var dbvwStatForLevel1DBMaintenance_MSSQL in dbvwStatForLevel1DBMaintenance_MSSQLs)
                {
                    stopToken.ThrowIfCancellationRequested();

                    if (dbvwStatForLevel1DBMaintenance_MSSQL.PctModsSinceLastStatsUpdate > MSSQL_UpdateStatisticsThreshold_PctModsSinceLastStatsUpdate)
                    {
                        // A table whose name can't safely be placed in the statement is skipped, with a warning, and the rest are still maintained.
                        if (!IsMaintainableObject($"table {dbvwStatForLevel1DBMaintenance_MSSQL.SchemaName}.{dbvwStatForLevel1DBMaintenance_MSSQL.TableName}", dbvwStatForLevel1DBMaintenance_MSSQL.SchemaName, dbvwStatForLevel1DBMaintenance_MSSQL.TableName))
                        {
                            skippedTableCount++;
                            continue;
                        }

                        logger.Info($"Updating statistics for table {dbvwStatForLevel1DBMaintenance_MSSQL.SchemaName}.{dbvwStatForLevel1DBMaintenance_MSSQL.TableName} [modifications since last statistics update:  {dbvwStatForLevel1DBMaintenance_MSSQL.PctModsSinceLastStatsUpdate}%].");
                        await TryLevel1TableOperationAsync($"update statistics on table {dbvwStatForLevel1DBMaintenance_MSSQL.SchemaName}.{dbvwStatForLevel1DBMaintenance_MSSQL.TableName}", failures,
                            () => UpdateStatisticsForMSSQLTableAsync(dbvwStatForLevel1DBMaintenance_MSSQL, methodCancellationTokenSource, stopToken));
                    }
                }
            }
            else
            {
                logger.Info($"No tables found that need Level 1 maintenance.");
            }
            return new Level1RunOutcome(skippedTableCount, failures.FailedTableCount);
        }

        /// <summary>
        /// Executes Level 1 database maintenance (Postgres version). A table whose statement fails without ending the run is
        /// counted, and the run goes on to the next table: see <see cref="TryLevel1TableOperationAsync"/>. A table that needs a
        /// vacuum and an analyze is one unit: if its VACUUM fails - refused, or timed out - its ANALYZE is not attempted, and
        /// the table counts once. An ANALYZE, which samples the table, would often finish where the VACUUM timed out, but the
        /// unit is kept: the Geotab DIG Adapter runs the two as one VACUUM (ANALYZE) statement, which can't be split, the
        /// table is attempted again in the next run, and autovacuum still analyzes it meanwhile.
        /// </summary>
        /// <param name="methodCancellationTokenSource">The <see cref="CancellationTokenSource"/>.</param>
        /// <param name="stopToken">The service's stop token: it ends the run's retries and its loop when the adapter stops. The database commands keep <paramref name="methodCancellationTokenSource"/>.</param>
        /// <returns>What the run did (<see cref="Level1RunOutcome"/>): the number of tables needing maintenance that were skipped because a name can't safely be placed in a maintenance statement (see <see cref="IsMaintainableObject"/>), and the number of tables whose maintenance failed.</returns>
        async Task<Level1RunOutcome> ExecuteLevel1DatabaseMaintenance_PG_Async(CancellationTokenSource methodCancellationTokenSource, CancellationToken stopToken)
        {
            var skippedTableCount = 0;
            var failures = new Level1FailureTracker();

            // Get a list of tables that need to be vacuumed and/or analyzed (based on the thresholds in the database view).
            var dbvwStatForLevel1DBMaintenance_PGs = await ReadMaintenanceViewAsync(dbvwStatForLevel1DBMaintenance_PGRepo, methodCancellationTokenSource, stopToken);

            if (dbvwStatForLevel1DBMaintenance_PGs.Count != 0)
            {
                logger.Info($"Found {dbvwStatForLevel1DBMaintenance_PGs.Count} tables that may need Level 1 maintenance.");
                logger.Info($"> Tables will be vacuumed and analyzed where the dead tuple ratio exceeds {PG_VacuumThreshold_DeadTupleRatio} OR the number of dead tuples exceeds {PG_VacuumThreshold_DeadTuplesCount}.");
                logger.Info($"> Tables will be analyzed where the ratio of modifications since last analyze exceeds {PG_AnalyzeThreshold_ModsSinceLastAnalyzeRatio}.");

                // Perform the necessary Level 1 maintanance steps for each table in need.
                foreach (var dbvwStatForLevel1DBMaintenance_PG in dbvwStatForLevel1DBMaintenance_PGs)
                {
                    stopToken.ThrowIfCancellationRequested();

                    // Decide what the table needs first, so that a table needing nothing is passed over without a word whatever its name.
                    var vacuumAndAnalyze = dbvwStatForLevel1DBMaintenance_PG.PctDeadTuples > PG_VacuumThreshold_DeadTupleRatio || dbvwStatForLevel1DBMaintenance_PG.DeadTuples > PG_VacuumThreshold_DeadTuplesCount;
                    var analyzeOnly = !vacuumAndAnalyze && dbvwStatForLevel1DBMaintenance_PG.PctModsSinceLastAnalyze > PG_AnalyzeThreshold_ModsSinceLastAnalyzeRatio;
                    if (!vacuumAndAnalyze && !analyzeOnly)
                    {
                        continue;
                    }

                    // A table whose name can't safely be placed in the statements is skipped, with a warning, and the rest are still maintained.
                    if (!IsMaintainableObject($"table {dbvwStatForLevel1DBMaintenance_PG.SchemaName}.{dbvwStatForLevel1DBMaintenance_PG.TableName}", dbvwStatForLevel1DBMaintenance_PG.SchemaName, dbvwStatForLevel1DBMaintenance_PG.TableName))
                    {
                        skippedTableCount++;
                        continue;
                    }

                    if (vacuumAndAnalyze)
                    {
                        logger.Info($"Vacuuming & analyzing table {dbvwStatForLevel1DBMaintenance_PG.SchemaName}.{dbvwStatForLevel1DBMaintenance_PG.TableName} [dead tuple ratio: {dbvwStatForLevel1DBMaintenance_PG.PctDeadTuples}; dead tuples: {dbvwStatForLevel1DBMaintenance_PG.DeadTuples}].");
                        // One unit: a VACUUM that fails skips the table's ANALYZE, and the table counts once.
                        await TryLevel1TableOperationAsync($"vacuum and analyze table {dbvwStatForLevel1DBMaintenance_PG.SchemaName}.{dbvwStatForLevel1DBMaintenance_PG.TableName}", failures,
                            () => VacuumPostgresTableAsync(dbvwStatForLevel1DBMaintenance_PG, methodCancellationTokenSource, stopToken),
                            () => AnalyzePostgresTableAsync(dbvwStatForLevel1DBMaintenance_PG, methodCancellationTokenSource, stopToken));
                    }
                    else
                    {
                        logger.Info($"Analyzing table {dbvwStatForLevel1DBMaintenance_PG.SchemaName}.{dbvwStatForLevel1DBMaintenance_PG.TableName} [modification ratio since last analyze: {dbvwStatForLevel1DBMaintenance_PG.PctModsSinceLastAnalyze}].");
                        await TryLevel1TableOperationAsync($"analyze table {dbvwStatForLevel1DBMaintenance_PG.SchemaName}.{dbvwStatForLevel1DBMaintenance_PG.TableName}", failures,
                            () => AnalyzePostgresTableAsync(dbvwStatForLevel1DBMaintenance_PG, methodCancellationTokenSource, stopToken));
                    }
                }
            }
            else
            {
                logger.Info($"No tables found that need Level 1 maintenance.");
            }
            return new Level1RunOutcome(skippedTableCount, failures.FailedTableCount);
        }

        /// <summary>
        /// Executes Level 2 database maintenance if it has never been run or if the interval since it was last run has elapsed.
        /// <para>
        /// A failure is handled as Level 1's is: logged, returned as a record whose Success is false, and the iteration
        /// continues. The other services are released from the pause either way.
        /// </para>
        /// <para>
        /// A failure of one index's statement is not a failure of the run (see <see cref="TryLevel2IndexOperationAsync"/>): it
        /// is logged and counted, and the run goes on. A run that visited every candidate is recorded as successful even when
        /// some of its index operations failed - as one that skipped an index with an odd name is - and its completion line is
        /// then a warning that counts them. Recording it as failed would not get the index fixed, and would change the schedule:
        /// both PostgreSQL Level 2 views measure their large indexes again once a week, counted from the last successful run, so
        /// a failed run would have them measured on every run; and a failed run is spaced from its end, which would start each
        /// night's run later in the window.
        /// </para>
        /// </summary>
        /// <param name="methodCancellationTokenSource">The <see cref="CancellationTokenSource"/>.</param>
        /// <param name="stopToken">The service's stop token: it ends the wait for the other services and the publisher, and the run's retries and its loops, when the adapter stops. The database commands keep <paramref name="methodCancellationTokenSource"/>.</param>
        /// <returns></returns>
        internal async Task<DbDBMaintenanceLog2> ExecuteLevel2DatabaseMaintenanceIfNeededAsync(CancellationTokenSource methodCancellationTokenSource, CancellationToken stopToken)
        {
            CancellationToken methodCancellationToken = methodCancellationTokenSource.Token;

            DbDBMaintenanceLog2 dbDBMaintenanceLog2 = null;

            // Calculate metrics to determine if Level 2 maintenance should be executed.
            var currentDateTimeUtc = DateTime.UtcNow;
            var level2DbMaintenanceEnabled = adapterConfiguration.EnableLevel2DatabaseMaintenance;
            // A failed run is spaced from its END: see DatabaseMaintenanceLevelSchedule.
            var level2DbMaintenanceIntervalElapsed = DatabaseMaintenanceLevelSchedule.IsDue(LatestLevel2DbDBMaintenanceLog2, adapterConfiguration.Level2DatabaseMaintenanceIntervalMinutes, currentDateTimeUtc);

            // Whether the maintenance window allows a run now and, if it does, when the run must stop starting new index
            // operations. Two things this used to get wrong are corrected in Level2DatabaseMaintenanceWindow. The end of
            // the window was passed as a stop time even with the window DISABLED - the shipped default - so every run
            // beginning after 07:00 UTC with the default window paused every other service and then maintained nothing,
            // while logging that it had completed successfully. And only TODAY's window was considered, so the part of an
            // enabled window falling after midnight UTC - when it is yesterday's window that is open - was never used.
            var (withinMaintenanceWindow, level2DbMaintenanceStopTimeUtc) = Level2DatabaseMaintenanceWindow.Evaluate(adapterConfiguration.EnableLevel2DatabaseMaintenanceWindow, adapterConfiguration.Level2DatabaseMaintenanceWindowStartTimeUTC, adapterConfiguration.Level2DatabaseMaintenanceWindowMaxMinutes, currentDateTimeUtc);

            var executeLevel2DbMaintenance = level2DbMaintenanceEnabled && level2DbMaintenanceIntervalElapsed && withinMaintenanceWindow;

            // If Level 2 maintenance is enabled and hasn't been run today and the current time is within the maintenance window, execute Level 2 maintenance.
            if (executeLevel2DbMaintenance)
            {
                var startTimeUtc = DateTime.UtcNow;
                GcapMaintenancePause publisherPause = null;
                try
                {
                    // With the batch manifest switched on, ask the Cloud Analytics Publisher to pause too.
                    publisherPause = await BeginPublisherPauseIfEnabledAsync(GcapMaintenanceOperation.Level2, methodCancellationToken);

                    // Trigger a pause and wait for the other services (and the publisher) to pause before proceeding with database maintenance. If the other services don't pause within the timeout period, don't proceed with Level 2 database maintenance.
                    var otherServicesPaused = await PauseOtherServicesForDatabaseMaintenanceAsync(methodCancellationTokenSource, stopToken, false, publisherPause);
                    if (otherServicesPaused == false)
                    {
                        // Recorded as a failed run, so that it is spaced out like any other failure. Returning nothing left
                        // Level 2 due on every five-minute tick, each attempt holding the services that did pause for up to
                        // the timeout while waiting for the one that did not.
                        logger.Warn($"Skipping Level 2 database maintenance because other services{(publisherPause == null ? "" : " or the Cloud Analytics Publisher")} did not pause within the timeout period of {WaitTimeoutMinutesForPausingOtherServices} minutes. It is recorded as a failed run and will not be attempted again for {adapterConfiguration.Level2DatabaseMaintenanceIntervalMinutes} minute(s).");
                        var skippedAtUtc = DateTime.UtcNow;
                        return new DbDBMaintenanceLog2
                        {
                            DatabaseWriteOperationType = Common.DatabaseWriteOperationType.Insert,
                            MaintenanceTypeId = (short)DBMaintenanceType.Level2.Id,
                            StartTimeUtc = skippedAtUtc,
                            EndTimeUtc = skippedAtUtc,
                            Success = false,
                            RecordLastChangedUtc = skippedAtUtc
                        };
                    }

                    logger.Info($"Starting Level 2 database maintenance.");

                    startTimeUtc = DateTime.UtcNow;
                    Level2RunOutcome level2RunOutcome;

                    // Level 2 maintenance steps differ between database types.
                    switch (adapterContext.ProviderType)
                    {
                        // Postgres:
                        case ConnectionInfo.DataAccessProviderType.PostgreSQL:
                            level2RunOutcome = await ExecuteLevel2DatabaseMaintenance_PG_Async(level2DbMaintenanceStopTimeUtc, methodCancellationTokenSource, stopToken);
                            break;
                        // SQL Server:
                        case ConnectionInfo.DataAccessProviderType.SQLServer:
                            level2RunOutcome = await ExecuteLevel2DatabaseMaintenance_MSSQL_Async(level2DbMaintenanceStopTimeUtc, methodCancellationTokenSource, stopToken);
                            break;
                        default:
                            throw new Exception($"The provider type '{adapterContext.ProviderType}' is not supported.");
                    }

                    var endTimeUtc = DateTime.UtcNow;
                    var duration = endTimeUtc - startTimeUtc;
                    var skippedIndexCount = level2RunOutcome.SkippedIndexCount;
                    var skippedIndexesNote = skippedIndexCount > 0 ? $". {skippedIndexCount} index(es) skipped because their names can't safely be placed in a maintenance statement; see the warnings above." : "";
                    if (level2RunOutcome.FailedOperationCount == 0)
                    {
                        logger.Info($"Level 2 database maintenance completed successfully. Duration: {duration}{skippedIndexesNote}");
                    }
                    else
                    {
                        // Still a successful run (see the summary above): the warning, with an Error line for each failed operation, is what says that indexes went unmaintained.
                        var lockSkippedTablesNote = level2RunOutcome.LockSkippedTableCount > 0 ? $"; {level2RunOutcome.LockSkippedTableCount} table(s) passed over for the rest of this run after a lock timeout" : "";
                        logger.Warn($"Level 2 database maintenance completed with {level2RunOutcome.FailedOperationCount} index operation(s) failed; see the errors above{lockSkippedTablesNote}. The run is recorded as successful, and the failed operations will be attempted again in the next run. Duration: {duration}{skippedIndexesNote}");
                    }

                    // Create a new DbDBMaintenanceLog2 record for the Level 1 maintenance.
                    dbDBMaintenanceLog2 = new DbDBMaintenanceLog2
                    {
                        DatabaseWriteOperationType = Common.DatabaseWriteOperationType.Insert,
                        MaintenanceTypeId = (short)DBMaintenanceType.Level2.Id,
                        StartTimeUtc = startTimeUtc,
                        EndTimeUtc = endTimeUtc,
                        Success = true,
                        RecordLastChangedUtc = DateTime.UtcNow
                    };

                    methodCancellationToken.ThrowIfCancellationRequested();
                }
                catch (Exception ex) when (ex is not OperationCanceledException && ex is not AdapterDatabaseConnectionException)
                {
                    // A failure is logged and recorded, and does NOT stop the iteration - the pause is released below and
                    // the iteration's records are still persisted. Nothing used to catch a failure here: it reached the
                    // service's last-resort handler, which logs at Fatal, and Fatal kills the process. A missing grant on
                    // pgstattuple did exactly that, on the second iteration after every start.
                    exceptionHelper.LogException(ex, NLogLogLevelName.Error, $"{CurrentClassName} Level 2 database maintenance failed. The other services will now resume, and Level 2 will not be attempted again for {adapterConfiguration.Level2DatabaseMaintenanceIntervalMinutes} minute(s)");

                    // Record the failed run. Its EndTimeUtc is what lets the interval gate above space the next attempt.
                    var failedRunEndTimeUtc = DateTime.UtcNow;
                    dbDBMaintenanceLog2 = new DbDBMaintenanceLog2
                    {
                        DatabaseWriteOperationType = Common.DatabaseWriteOperationType.Insert,
                        MaintenanceTypeId = (short)DBMaintenanceType.Level2.Id,
                        StartTimeUtc = startTimeUtc,
                        EndTimeUtc = failedRunEndTimeUtc,
                        Success = false,
                        RecordLastChangedUtc = failedRunEndTimeUtc
                    };
                }
                finally
                {
                    // Reset the state machine to normal so that other services can resume opertaion.
                    stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);

                    // Release the Cloud Analytics Publisher's pause, if it was asked to pause.
                    if (publisherPause != null)
                    {
                        await publisherPause.ReleaseAsync();
                    }
                }
            }
            return dbDBMaintenanceLog2;
        }

        /// <summary>
        /// Executes Level 2 database maintenance (SQL Server version).
        /// </summary>
        /// <param name="level2DbMaintenanceStopTimeUtc">The time at which to stop processing further indexes, or <c>null</c> when the maintenance window is disabled and the run should process every candidate.</param>
        /// <param name="methodCancellationTokenSource">The <see cref="CancellationTokenSource"/>.</param>
        /// <param name="stopToken">The service's stop token: it ends the run's retries and its loop when the adapter stops. The database commands keep <paramref name="methodCancellationTokenSource"/>.</param>
        /// <returns>What the run did (<see cref="Level2RunOutcome"/>): the number of indexes needing maintenance that were skipped because a name can't safely be placed in a maintenance statement (see <see cref="IsMaintainableObject"/>), an index counted once however many of its partitions need maintenance; the number of index operations that failed; and the number of tables passed over after a lock timeout.</returns>
        async Task<Level2RunOutcome> ExecuteLevel2DatabaseMaintenance_MSSQL_Async(DateTime? level2DbMaintenanceStopTimeUtc, CancellationTokenSource methodCancellationTokenSource, CancellationToken stopToken)
        {
            // The view returns a row for each partition of an index, so the indexes skipped are kept, to warn about and count each once.
            var skippedIndexes = new HashSet<(string SchemaName, string TableName, string IndexName)>();
            // The indexes rebuilt whole, whose other partitions' rows are passed over since the rebuild included them. Each is
            // kept by its schema, table and index names together: an index name is unique only within its table. A set
            // rather than the last index rebuilt, so that it holds whatever the order of the view's rows.
            var indexesRebuiltWhole = new HashSet<(string SchemaName, string TableName, string IndexName)>();
            // The indexes whose whole rebuild failed, kept the same way: their other partitions' rows would only repeat the
            // same rebuild, which would fail the same way, so they are passed over too.
            var indexesWholeRebuildFailed = new HashSet<(string SchemaName, string TableName, string IndexName)>();
            var failures = new Level2FailureTracker();

            // Get a list of indexes that need to be reorganized or reindexed (based on the thresholds in the database view).
            var indexRetrievalStartTimeUtc = DateTime.UtcNow;
            var dbvwStatForLevel2DBMaintenance_MSSQLs = await ReadMaintenanceViewAsync(dbvwStatForLevel2DBMaintenance_MSSQLRepo, methodCancellationTokenSource, stopToken);
            var indexRetrievalDuration = DateTime.UtcNow - indexRetrievalStartTimeUtc;

            if (dbvwStatForLevel2DBMaintenance_MSSQLs.Count != 0)
            {
                logger.Info($"Found {dbvwStatForLevel2DBMaintenance_MSSQLs.Count} indexes that may need Level 2 maintenance. Duration: {indexRetrievalDuration}");
                logger.Info($"> Indexes will be rebuilt where the percentage of highly-fragmented partitions exceeds {MSSQL_ReindexByTableThreshold_HighFragPartitionPct}%.");
                logger.Info($"> Index partitions will be rebuilt where the fragmentation percentage exceeds {MSSQL_ReindexThreshold_FragmentationPct}.");
                logger.Info($"> Index partitions will be reorganized where the fragmentation percentage exceeds {MSSQL_ReorganizeThreshold_FragmentationPct}.");

                // Perform the necessary Level 2 maintanance steps for each index in need.
                foreach (var dbvwStatForLevel2DBMaintenance_MSSQL in dbvwStatForLevel2DBMaintenance_MSSQLs)
                {
                    stopToken.ThrowIfCancellationRequested();

                    // Stop reindexing if the current time is past the maintenance window end time.
                    if (level2DbMaintenanceStopTimeUtc != null && DateTime.UtcNow > level2DbMaintenanceStopTimeUtc.Value)
                    {
                        logger.Info($"Skipping processing of remaining indexes because current time is past the maintenance window end time of {level2DbMaintenanceStopTimeUtc.Value}.");
                        break;
                    }

                    // If an entire index was rebuilt, skip any index partitions since they will have been included in the rebuild.
                    // Likewise if its whole rebuild failed: its other rows would repeat it.
                    var index = (dbvwStatForLevel2DBMaintenance_MSSQL.SchemaName, dbvwStatForLevel2DBMaintenance_MSSQL.TableName, dbvwStatForLevel2DBMaintenance_MSSQL.IndexName);
                    if (indexesRebuiltWhole.Contains(index) || indexesWholeRebuildFailed.Contains(index))
                    {
                        continue;
                    }

                    // A table whose statement stopped at a lock timeout is passed over for the rest of the run, with no statement.
                    var table = (dbvwStatForLevel2DBMaintenance_MSSQL.SchemaName, dbvwStatForLevel2DBMaintenance_MSSQL.TableName);
                    if (failures.LockedTables.Contains(table))
                    {
                        continue;
                    }

                    // Decide what the index or partition needs first, so that one needing nothing is passed over without a word whatever its name.
                    var rebuildWholeIndex = dbvwStatForLevel2DBMaintenance_MSSQL.PctHighFragPartitions > MSSQL_ReindexByTableThreshold_HighFragPartitionPct;
                    var rebuildPartition = !rebuildWholeIndex && dbvwStatForLevel2DBMaintenance_MSSQL.FragmentationPct > MSSQL_ReindexThreshold_FragmentationPct;
                    var reorganizePartition = !rebuildWholeIndex && !rebuildPartition && dbvwStatForLevel2DBMaintenance_MSSQL.FragmentationPct > MSSQL_ReorganizeThreshold_FragmentationPct;
                    if (!rebuildWholeIndex && !rebuildPartition && !reorganizePartition)
                    {
                        continue;
                    }

                    // An index whose name, or whose table's, can't safely be placed in the statements is skipped, with one warning however many of its partitions need maintenance, and the rest are still maintained.
                    if (skippedIndexes.Contains(index))
                    {
                        continue;
                    }
                    if (!IsMaintainableObject($"index {dbvwStatForLevel2DBMaintenance_MSSQL.IndexName} on table {dbvwStatForLevel2DBMaintenance_MSSQL.SchemaName}.{dbvwStatForLevel2DBMaintenance_MSSQL.TableName}", dbvwStatForLevel2DBMaintenance_MSSQL.SchemaName, dbvwStatForLevel2DBMaintenance_MSSQL.TableName, dbvwStatForLevel2DBMaintenance_MSSQL.IndexName))
                    {
                        skippedIndexes.Add(index);
                        continue;
                    }

                    if (rebuildWholeIndex)
                    {
                        logger.Info($"Rebuilding index {dbvwStatForLevel2DBMaintenance_MSSQL.IndexName} on table {dbvwStatForLevel2DBMaintenance_MSSQL.SchemaName}.{dbvwStatForLevel2DBMaintenance_MSSQL.TableName} [highly-fragmented partitions: {dbvwStatForLevel2DBMaintenance_MSSQL.PctHighFragPartitions}%].");
                        if (await TryLevel2IndexOperationAsync(() => RebuildMSSQLIndexAsync(dbvwStatForLevel2DBMaintenance_MSSQL, methodCancellationTokenSource, stopToken),
                            $"rebuild index {dbvwStatForLevel2DBMaintenance_MSSQL.IndexName} on table {dbvwStatForLevel2DBMaintenance_MSSQL.SchemaName}.{dbvwStatForLevel2DBMaintenance_MSSQL.TableName}", table, failures))
                        {
                            indexesRebuiltWhole.Add(index);
                        }
                        else
                        {
                            indexesWholeRebuildFailed.Add(index);
                        }
                    }
                    else if (rebuildPartition)
                    {
                        logger.Info($"Rebuilding index {dbvwStatForLevel2DBMaintenance_MSSQL.IndexName} partition {dbvwStatForLevel2DBMaintenance_MSSQL.PartitionNumber} on table {dbvwStatForLevel2DBMaintenance_MSSQL.SchemaName}.{dbvwStatForLevel2DBMaintenance_MSSQL.TableName} [fragmentation percentage: {dbvwStatForLevel2DBMaintenance_MSSQL.FragmentationPct}].");
                        await TryLevel2IndexOperationAsync(() => RebuildMSSQLIndexPartitionAsync(dbvwStatForLevel2DBMaintenance_MSSQL, methodCancellationTokenSource, stopToken),
                            $"rebuild index {dbvwStatForLevel2DBMaintenance_MSSQL.IndexName} partition {dbvwStatForLevel2DBMaintenance_MSSQL.PartitionNumber} on table {dbvwStatForLevel2DBMaintenance_MSSQL.SchemaName}.{dbvwStatForLevel2DBMaintenance_MSSQL.TableName}", table, failures);
                    }
                    else
                    {
                        logger.Info($"Reorganizing index {dbvwStatForLevel2DBMaintenance_MSSQL.IndexName} partition {dbvwStatForLevel2DBMaintenance_MSSQL.PartitionNumber} on table {dbvwStatForLevel2DBMaintenance_MSSQL.SchemaName}.{dbvwStatForLevel2DBMaintenance_MSSQL.TableName} [fragmentation percentage: {dbvwStatForLevel2DBMaintenance_MSSQL.FragmentationPct}].");
                        await TryLevel2IndexOperationAsync(() => ReorganizeMSSQLIndexPartitionAsync(dbvwStatForLevel2DBMaintenance_MSSQL, methodCancellationTokenSource, stopToken),
                            $"reorganize index {dbvwStatForLevel2DBMaintenance_MSSQL.IndexName} partition {dbvwStatForLevel2DBMaintenance_MSSQL.PartitionNumber} on table {dbvwStatForLevel2DBMaintenance_MSSQL.SchemaName}.{dbvwStatForLevel2DBMaintenance_MSSQL.TableName}", table, failures);
                    }
                }
            }
            else
            {
                logger.Info($"No indexes found that need Level 2 maintenance.");
            }
            return new Level2RunOutcome(skippedIndexes.Count, failures.FailedOperationCount, failures.LockedTables.Count);
        }

        /// <summary>
        /// Executes Level 2 database maintenance (Postgres version).
        /// </summary>
        /// <param name="level2DbMaintenanceStopTimeUtc">The time at which to stop processing further indexes, or <c>null</c> when the maintenance window is disabled and the run should process every candidate.</param>
        /// <param name="methodCancellationTokenSource">The <see cref="CancellationTokenSource"/>.</param>
        /// <param name="stopToken">The service's stop token: it ends the run's retries and its loop when the adapter stops. The database commands keep <paramref name="methodCancellationTokenSource"/>.</param>
        /// <returns>What the run did (<see cref="Level2RunOutcome"/>): the number of indexes needing maintenance that were skipped because a name can't safely be placed in a maintenance statement (see <see cref="IsMaintainableObject"/>), the number of index operations that failed, and the number of tables passed over after a lock timeout.</returns>
        async Task<Level2RunOutcome> ExecuteLevel2DatabaseMaintenance_PG_Async(DateTime? level2DbMaintenanceStopTimeUtc, CancellationTokenSource methodCancellationTokenSource, CancellationToken stopToken)
        {
            var skippedIndexCount = 0;
            var failures = new Level2FailureTracker();

            // Get a list of indexes that need to be reindexed (based on the thresholds in the database view).
            var indexRetrievalStartTimeUtc = DateTime.UtcNow;
            var dbvwStatForLevel2DBMaintenance_PGs = await ReadMaintenanceViewAsync(dbvwStatForLevel2DBMaintenance_PGRepo, methodCancellationTokenSource, stopToken);
            var indexRetrievalDuration = DateTime.UtcNow - indexRetrievalStartTimeUtc;

            if (dbvwStatForLevel2DBMaintenance_PGs.Count != 0)
            {
                var measuredIndexCount = dbvwStatForLevel2DBMaintenance_PGs.Count(row => row.IndexBloatRatioMeasured);
                logger.Info($"Found {dbvwStatForLevel2DBMaintenance_PGs.Count} indexes that may need Level 2 maintenance; {measuredIndexCount} were measured with pgstattuple, the rest ruled out from the catalog. Duration: {indexRetrievalDuration}");
                logger.Info($"> Indexes will be rebuilt where the measured bloat ratio exceeds {PG_ReindexThreshold_BloatRatio} AND the index size exceeds {PG_ReindexThreshold_IndexSizeBytes} bytes.");

                // Perform the necessary Level 2 maintanance steps for each index in need.
                foreach (var dbvwStatForLevel2DBMaintenance_PG in dbvwStatForLevel2DBMaintenance_PGs)
                {
                    stopToken.ThrowIfCancellationRequested();

                    // Stop reindexing if the current time is past the maintenance window end time.
                    if (level2DbMaintenanceStopTimeUtc != null && DateTime.UtcNow > level2DbMaintenanceStopTimeUtc.Value)
                    {
                        logger.Info($"Skipping processing of remaining indexes because current time is past the maintenance window end time of {level2DbMaintenanceStopTimeUtc.Value}.");
                        break;
                    }

                    if (PostgreSqlLevel2IndexSelection.ShouldReindex(dbvwStatForLevel2DBMaintenance_PG, PG_ReindexThreshold_BloatRatio, PG_ReindexThreshold_IndexSizeBytes))
                    {
                        // A table whose statement stopped at a lock timeout is passed over for the rest of the run, with no statement.
                        // It is the view's table, which for a partitioned table is the partition the index belongs to.
                        var table = (dbvwStatForLevel2DBMaintenance_PG.SchemaName, dbvwStatForLevel2DBMaintenance_PG.TableName);
                        if (failures.LockedTables.Contains(table))
                        {
                            continue;
                        }

                        // An index whose name can't safely be placed in the statement is skipped, with a warning, and the rest are still maintained. The statement names no table.
                        if (!IsMaintainableObject($"index {dbvwStatForLevel2DBMaintenance_PG.SchemaName}.{dbvwStatForLevel2DBMaintenance_PG.IndexName}", dbvwStatForLevel2DBMaintenance_PG.SchemaName, dbvwStatForLevel2DBMaintenance_PG.IndexName))
                        {
                            skippedIndexCount++;
                            continue;
                        }

                        logger.Info($"Reindexing index {dbvwStatForLevel2DBMaintenance_PG.SchemaName}.{dbvwStatForLevel2DBMaintenance_PG.IndexName} [bloat ratio: {dbvwStatForLevel2DBMaintenance_PG.IndexBloatRatio}; index size: {dbvwStatForLevel2DBMaintenance_PG.IndexSizeText}].");
                        await TryLevel2IndexOperationAsync(() => ReindexPostgresIndexAsync(dbvwStatForLevel2DBMaintenance_PG, methodCancellationTokenSource, stopToken),
                            $"reindex index {dbvwStatForLevel2DBMaintenance_PG.SchemaName}.{dbvwStatForLevel2DBMaintenance_PG.IndexName} on table {dbvwStatForLevel2DBMaintenance_PG.SchemaName}.{dbvwStatForLevel2DBMaintenance_PG.TableName}", table, failures);
                    }
                }
            }
            else
            {
                logger.Info($"No indexes found that need Level 2 maintenance.");
            }
            return new Level2RunOutcome(skippedIndexCount, failures.FailedOperationCount, failures.LockedTables.Count);
        }

        /// <summary>
        /// What one Level 2 run's loop did, for its completion line.
        /// </summary>
        /// <param name="SkippedIndexCount">The indexes needing maintenance that were skipped because a name can't safely be placed in a maintenance statement.</param>
        /// <param name="FailedOperationCount">The index operations that failed without ending the run, each lock timeout's among them.</param>
        /// <param name="LockSkippedTableCount">The tables passed over for the rest of the run after a lock timeout.</param>
        readonly record struct Level2RunOutcome(int SkippedIndexCount, int FailedOperationCount, int LockSkippedTableCount);

        /// <summary>
        /// The index operations of one Level 2 run that failed without ending it: how many, the tables passed over after a lock
        /// timeout, and how many lock timeouts there have been.
        /// </summary>
        sealed class Level2FailureTracker
        {
            public int FailedOperationCount { get; set; }
            public int LockTimeoutCount { get; set; }
            public HashSet<(string SchemaName, string TableName)> LockedTables { get; } = new HashSet<(string SchemaName, string TableName)>();
        }

        /// <summary>
        /// Runs one Level 2 index operation - <paramref name="indexOperationAsync"/>, one of the statement methods - and handles
        /// its failure by what <see cref="DatabaseResilienceHelper.ClassifyMaintenanceStatementFailure(Exception)"/> says it
        /// means for the run.
        /// <list type="bullet">
        /// <item>The database refused this one statement (<see cref="MaintenanceStatementFailureScope.ThisObject"/>): an Error
        /// line names the operation, its index and table and the database's message, the failure is counted, and the run goes
        /// on. One index that can't be maintained - a paused resumable operation, a read-only filegroup, a missing permission,
        /// an error raised by an index expression - used to fail the whole run, on every run, leaving every index after it
        /// unmaintained.</item>
        /// <item>A lock timeout (<see cref="MaintenanceStatementFailureScope.ThisTableLocked"/>): the same, and the table is
        /// passed over for the rest of the run, since its other statements would wait for the same lock. Only the first in a
        /// run: a second lock timeout ends the run (logged, then rethrown to be recorded as a failed run), so that a database
        /// whose tables are all locked costs at most two lock_timeout waits, not one for every table.</item>
        /// <item>Anything else (<see cref="MaintenanceStatementFailureScope.RunEnding"/>) - a stop, a lost connection, a
        /// database-wide error, a statement timeout, a non-database exception - is rethrown unchanged, and ends the run as
        /// it always has.</item>
        /// </list>
        /// The statement methods log every failure with its stack trace before this sees it; the line logged here is the one
        /// that says what the failure means for the run.
        /// </summary>
        /// <param name="indexOperationAsync">Runs the operation's statement.</param>
        /// <param name="operationDescription">The operation, its index and table (and partition), as in "rebuild index X on table dbo.Y".</param>
        /// <param name="table">The schema and table the operation's index belongs to.</param>
        /// <param name="failures">The run's failures so far.</param>
        /// <returns><c>true</c> if the operation succeeded; <c>false</c> if it failed without ending the run.</returns>
        async Task<bool> TryLevel2IndexOperationAsync(Func<Task> indexOperationAsync, string operationDescription, (string SchemaName, string TableName) table, Level2FailureTracker failures)
        {
            try
            {
                await indexOperationAsync();
                return true;
            }
            catch (Exception ex) when (DatabaseResilienceHelper.ClassifyMaintenanceStatementFailure(ex) is var failureScope && failureScope != MaintenanceStatementFailureScope.RunEnding)
            {
                var databaseMessage = ex.GetBaseException().Message;
                if (failureScope == MaintenanceStatementFailureScope.ThisTableLocked)
                {
                    failures.LockTimeoutCount++;
                    if (failures.LockTimeoutCount > 1)
                    {
                        logger.Error($"Level 2 database maintenance could not {operationDescription}, because it waited longer than the lock timeout for a lock on the table. The database's message: {databaseMessage} This is the second lock timeout in this run, which ends the run; it is recorded as a failed run.");
                        throw;
                    }
                    failures.FailedOperationCount++;
                    failures.LockedTables.Add(table);
                    logger.Error($"Level 2 database maintenance could not {operationDescription}, because it waited longer than the lock timeout for a lock on the table. The database's message: {databaseMessage} This index operation is counted as failed; the table's other indexes are passed over for the rest of this run, and the run goes on. A second lock timeout in this run would end it.");
                    return false;
                }
                failures.FailedOperationCount++;
                logger.Error($"Level 2 database maintenance could not {operationDescription}. The database's message: {databaseMessage} This index operation is counted as failed, and the run goes on to the next index.");
                return false;
            }
        }

        /// <summary>
        /// What one Level 1 run's loop did, for its completion line.
        /// </summary>
        /// <param name="SkippedTableCount">The tables needing maintenance that were skipped because a name can't safely be placed in a maintenance statement.</param>
        /// <param name="FailedTableCount">The tables whose maintenance failed without ending the run, a lock timeout's or a statement timeout's table among them.</param>
        readonly record struct Level1RunOutcome(int SkippedTableCount, int FailedTableCount);

        /// <summary>
        /// The tables of one Level 1 run whose maintenance failed without ending it: how many, how many lock timeouts there
        /// have been, and how long the statements that timed out have taken between them (<see cref="Level1TimeoutBudget"/>).
        /// The two kinds of timeout are counted apart: a statement timeout is not a lock timeout.
        /// </summary>
        sealed class Level1FailureTracker
        {
            public int FailedTableCount { get; set; }
            public int LockTimeoutCount { get; set; }
            public TimeSpan TimedOutStatementTime { get; set; }
        }

        /// <summary>
        /// Runs one Level 1 table's maintenance - <paramref name="statementsAsync"/>, its statement method or methods, in
        /// order - and handles its failure by what <see cref="DatabaseResilienceHelper.ClassifyLevel1TableStatementFailure(Exception)"/>
        /// says it means for the run, as <see cref="TryLevel2IndexOperationAsync"/> does for an index.
        /// <list type="bullet">
        /// <item>The database refused the table's statement (<see cref="MaintenanceStatementFailureScope.ThisObject"/>): an
        /// Error line names the operation, its table and the database's message, the table is counted as failed, and the run
        /// goes on to the next table. One table that can't be maintained - a missing permission on SQL Server, an error raised by
        /// an index expression that ANALYZE evaluates, a trigger refusing UPDATE STATISTICS - used to fail the whole run, on every
        /// run, leaving every table after it unmaintained. (On PostgreSQL, VACUUM and ANALYZE don't refuse a table the login may
        /// not maintain: they skip it with a server warning, and it is logged as maintained.)</item>
        /// <item>A lock timeout (<see cref="MaintenanceStatementFailureScope.ThisTableLocked"/>): the same, the first time in a
        /// run. A second lock timeout ends the run (logged, then rethrown to be recorded as a failed run), so that a database
        /// whose tables are all locked costs at most two lock_timeout waits, not one for every table.</item>
        /// <item>A statement that timed out (<see cref="MaintenanceStatementFailureScope.ThisTableTimedOut"/>) - a
        /// statement_timeout or transaction_timeout set for the adapter's login or database, a cancel of the statement, or
        /// the command timeout: the same, with how long the statement's call took, retries included, and the provider's message,
        /// and that time is added to the time the run's timed-out statements have taken. The timeout that brings that total to
        /// <see cref="Level1TimeoutBudget"/> or more ends the run instead (logged, then rethrown to be recorded as a failed run;
        /// its table is not counted). A timeout used to end the run, on every run: a statement_timeout shorter than one large
        /// table's maintenance left every table after it unmaintained. Lock timeouts and statement timeouts are counted apart.</item>
        /// <item>Anything else (<see cref="MaintenanceStatementFailureScope.RunEnding"/>) - a stop, a lost connection, a
        /// database-wide error, a non-database exception - is rethrown unchanged, and ends the run as it always has. A
        /// pg_terminate_backend of the statement's session (57P01) is a lost connection: the statement is retried as for one
        /// (<see cref="MaxMaintenanceStatementRetries"/>), and the run ends if the retries end the same way. A pg_cancel_backend
        /// (57014) is a timeout: it fails only the table.</item>
        /// </list>
        /// The statement methods log every failure with its stack trace before this sees it; the line logged here is the one
        /// that says what the failure means for the run.
        /// </summary>
        /// <param name="operationDescription">The operation and its table, as in "update statistics on table dbo.Y".</param>
        /// <param name="failures">The run's failures so far.</param>
        /// <param name="statementsAsync">Run the table's statements, one each, in order: on PostgreSQL, a vacuum and its analyze are one unit, and a failure of the first skips the second. Each is timed on its own, retries included, so that only a timed-out statement's call counts towards <see cref="Level1TimeoutBudget"/>.</param>
        /// <returns><c>true</c> if the table's maintenance succeeded; <c>false</c> if it failed without ending the run.</returns>
        async Task<bool> TryLevel1TableOperationAsync(string operationDescription, Level1FailureTracker failures, params Func<Task>[] statementsAsync)
        {
            long statementStartTimestamp = 0;
            try
            {
                foreach (var statementAsync in statementsAsync)
                {
                    statementStartTimestamp = Level1TimeProvider.GetTimestamp();
                    await statementAsync();
                }
                return true;
            }
            catch (Exception ex) when (DatabaseResilienceHelper.ClassifyLevel1TableStatementFailure(ex) is var failureScope && failureScope != MaintenanceStatementFailureScope.RunEnding)
            {
                var databaseMessage = ex.GetBaseException().Message;
                if (failureScope == MaintenanceStatementFailureScope.ThisTableTimedOut)
                {
                    var timedOutAfter = Level1TimeProvider.GetElapsedTime(statementStartTimestamp);
                    failures.TimedOutStatementTime += timedOutAfter;
                    var timeoutMessage = $"Level 1 database maintenance could not {operationDescription}, because the statement timed out; it took {FormatLevel1Duration(timedOutAfter)} in all, retries included. The database's message: {ProviderMessage(ex)}";
                    if (failures.TimedOutStatementTime >= Level1TimeoutBudget)
                    {
                        logger.Error($"{timeoutMessage} The statements that timed out in this run have taken {FormatLevel1Duration(failures.TimedOutStatementTime)} in all, which reaches the limit of {FormatLevel1Duration(Level1TimeoutBudget)}; this ends the run, and it is recorded as a failed run.");
                        throw;
                    }
                    failures.FailedTableCount++;
                    logger.Error($"{timeoutMessage} This table is counted as failed, and the run goes on to the next table. The statements that timed out in this run have taken {FormatLevel1Duration(failures.TimedOutStatementTime)} in all; a timeout that brings that to {FormatLevel1Duration(Level1TimeoutBudget)} ends the run.");
                    return false;
                }
                if (failureScope == MaintenanceStatementFailureScope.ThisTableLocked)
                {
                    failures.LockTimeoutCount++;
                    if (failures.LockTimeoutCount > 1)
                    {
                        logger.Error($"Level 1 database maintenance could not {operationDescription}, because it waited longer than the lock timeout for a lock on the table. The database's message: {databaseMessage} This is the second lock timeout in this run, which ends the run; it is recorded as a failed run.");
                        throw;
                    }
                    failures.FailedTableCount++;
                    logger.Error($"Level 1 database maintenance could not {operationDescription}, because it waited longer than the lock timeout for a lock on the table. The database's message: {databaseMessage} This table is counted as failed, and the run goes on to the next table. A second lock timeout in this run would end it.");
                    return false;
                }
                failures.FailedTableCount++;
                logger.Error($"Level 1 database maintenance could not {operationDescription}. The database's message: {databaseMessage} This table is counted as failed, and the run goes on to the next table.");
                return false;
            }
        }

        /// <summary>
        /// The message of the first provider exception in the failure's chain - SqlClient's SqlException, or Npgsql's
        /// PostgresException or NpgsqlException, each a <see cref="System.Data.Common.DbException"/> - or, if there is none,
        /// of its innermost exception. For a timeout it is what the database or its client said: the innermost exception of
        /// SqlClient's command timeout is a Win32Exception, "The wait operation timed out", which doesn't say what timed out.
        /// </summary>
        static string ProviderMessage(Exception exception)
        {
            for (var nestedException = exception; nestedException != null; nestedException = nestedException.InnerException)
            {
                if (nestedException is System.Data.Common.DbException)
                {
                    return nestedException.Message;
                }
            }
            return exception.GetBaseException().Message;
        }

        /// <summary>
        /// A duration for a Level 1 timeout's line, as hh:mm:ss, cut down to the whole second rather than rounded: the same for
        /// a statement's own time and for the run's running total, so that a statement's time never shows as more than the
        /// total it is part of, and a total still under <see cref="Level1TimeoutBudget"/> never shows as the limit.
        /// </summary>
        static string FormatLevel1Duration(TimeSpan duration) => TimeSpan.FromSeconds(Math.Floor(duration.TotalSeconds)).ToString();

        /// <summary>
        /// Gets the <see cref="DbDBPartitionInfo2"/> record and populates the <see cref="CurrentDbDBPartitionInfo2"/> property of this class.
        /// </summary>
        /// <returns></returns>
        async Task GetCurrentDBPartitionInfoAsync()
        {
            try
            {
                // Get all DbDBPartitionInfo2 records.
                var dbDBPartitionInfo2s = new List<DbDBPartitionInfo2>();
                await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async pollyContext =>
                {
                    using (var uow = adapterContext.CreateUnitOfWork(adapterContext.Database))
                    {
                        // No deadline: BaseRepository checks this token only once the read has succeeded, so a deadline here turned a read
                        // that outlasted it - completed by the repository's own retry - into a cancellation after the fact. The command
                        // timeout bounds the read.
                        using var readCancellationTokenSource = new CancellationTokenSource();
                        dbDBPartitionInfo2s = (List<DbDBPartitionInfo2>)await dbDBPartitionInfo2Repo.GetAllAsync(readCancellationTokenSource);
                    }
                }, new Context());

                // If no DbDBPartitionInfo2 records were found, it means that the partitioning procedure was not executed to partition the database prior to running this application. Throw an exception.
                if (dbDBPartitionInfo2s.Count == 0)
                {
                    throw new Exception($"No {nameof(DbDBPartitionInfo2)} record was found, indicating that {adapterDatabaseObjectNames.PartitioningProcedureName} was not executed to partition the database before this application was started.");
                }
                else if (dbDBPartitionInfo2s.Count > 1)
                {
                    throw new Exception($"More than one {nameof(DbDBPartitionInfo2)} record was found. This should not happen.");
                }
                else
                {
                    // Get the first DbDBPartitionInfo2 record.
                    CurrentDbDBPartitionInfo2 = dbDBPartitionInfo2s[0];
                }
            }
            catch (OperationCanceledException ex) when (AdapterStopTokens.IsStop(ex, adapterStopTokens.Stopping, adapterStopTokens))
            {
                // The adapter is stopping: rethrown as itself, so that the service ends cancelled rather than failing.
                throw;
            }
            catch (Exception ex)
            {
                string errorMessage = $"{DefaultErrorMessagePrefix}\nMESSAGE [{ex.Message}]; \nSOURCE [{ex.Source}]; \nSTACK TRACE [{ex.StackTrace}]";
                logger.Error(errorMessage);
                throw new Exception(errorMessage, ex);
            }
        }

        /// <summary>
        /// Gets the latest <see cref="DbDBMaintenanceLog2"/> record (if any) for each <see cref="DBMaintenanceType"/> and populates the corresponding properties of this class.
        /// </summary>
        /// <param name="stopToken">The service's stop token, which ends the read's retries when the adapter stops; <see cref="CancellationToken.None"/> from <see cref="StartAsync(CancellationToken)"/>, where a stop during start-up behaves as before. The read itself keeps its own token.</param>
        /// <returns></returns>
        async Task GetLatestDBMaintenanceLogsByTypeAsync(CancellationToken stopToken)
        {
            try
            {
                // Get all DBMaintenanceLog2 records.
                var dbDBMaintenanceLog2s = new List<DbDBMaintenanceLog2>();
                await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async (pollyContext, _) =>
                {
                    using (var uow = adapterContext.CreateUnitOfWork(adapterContext.Database))
                    {
                        // No deadline: BaseRepository checks this token only once the read has succeeded, so a deadline here turned a read
                        // that outlasted it - completed by the repository's own retry - into a cancellation after the fact. The command
                        // timeout bounds the read.
                        using var readCancellationTokenSource = new CancellationTokenSource();
                        dbDBMaintenanceLog2s = (List<DbDBMaintenanceLog2>)await dbDBMaintenanceLog2Repo.GetAllAsync(readCancellationTokenSource);
                    }
                }, new Context(), stopToken);

                // If any DBMaintenanceLog2 records were returned, get the latest one for each maintenance type and set the properties accordingly.
                if (dbDBMaintenanceLog2s.Count != 0)
                {
                    LatestLevel1DbDBMaintenanceLog2 = dbDBMaintenanceLog2s
                        .Where(x => x.MaintenanceTypeId == DBMaintenanceType.Level1.Id)
                        .OrderByDescending(x => x.StartTimeUtc)
                        .FirstOrDefault();

                    LatestLevel2DbDBMaintenanceLog2 = dbDBMaintenanceLog2s
                        .Where(x => x.MaintenanceTypeId == DBMaintenanceType.Level2.Id)
                        .OrderByDescending(x => x.StartTimeUtc)
                        .FirstOrDefault();

                    LatestPartitionDbDBMaintenanceLog2 = dbDBMaintenanceLog2s
                        .Where(x => x.MaintenanceTypeId == DBMaintenanceType.Partition.Id)
                        .OrderByDescending(x => x.StartTimeUtc)
                        .FirstOrDefault();
                }
            }
            catch (OperationCanceledException ex) when (AdapterStopTokens.IsStop(ex, stopToken, adapterStopTokens))
            {
                // The adapter is stopping: rethrown as itself, so that the service ends cancelled rather than failing.
                throw;
            }
            catch (Exception ex)
            {
                string errorMessage = $"{DefaultErrorMessagePrefix}\nMESSAGE [{ex.Message}]; \nSOURCE [{ex.Source}]; \nSTACK TRACE [{ex.StackTrace}]";
                logger.Error(errorMessage);
                throw new Exception(errorMessage, ex);
            }
        }

        /// <summary>
        /// Whether a table or index that a maintenance view lists, and that needs maintenance, may be maintained: every one of
        /// its <paramref name="names"/> (schema, table, index) is safe to place in a maintenance statement. If one isn't, a
        /// warning naming the object, and quoting each name that isn't, is logged, and the object is skipped. The warning
        /// quotes the names because on SQL Server an index is skipped for its table's name too, and "rename it" alone would
        /// send the reader to the index.
        /// <para>
        /// A maintenance statement names its table or index in the SQL text itself, because an identifier cannot be a
        /// parameter, so only a name made of the unaccented letters A-Z and a-z, digits, underscores and hyphens, beginning
        /// with a letter or underscore, is placed in one. An accented letter fails the check too, though both engines accept
        /// one in a name. The adapter creates no other names, but a table or index created in the adapter's schema by
        /// someone else may have one. Such a name used to fail the whole run, on every run, so every object after it in the
        /// view's order went unmaintained until it was renamed or dropped: one odd name is no reason to leave the rest
        /// unmaintained. The methods that build each statement keep their own check, and still throw on such a name.
        /// </para>
        /// </summary>
        /// <param name="objectDescription">The object as the warning names it, such as "table dbo.Trips2".</param>
        /// <param name="names">The names that the object's maintenance statement would contain.</param>
        /// <returns><c>true</c> if every name may be placed in a maintenance statement; otherwise <c>false</c>, after logging the warning.</returns>
        bool IsMaintainableObject(string objectDescription, params string[] names)
        {
            // Distinct, so that an index named exactly as its table is quoted once.
            var unusableNames = names.Where(name => name == null || stringHelper.IsValidIdentifierForDatabaseObject(name) == false).Distinct().ToList();
            if (unusableNames.Count == 0)
            {
                return true;
            }
            var quotedUnusableNames = string.Join(", ", unusableNames.Select(name => name == null ? "(none)" : $"'{name}'"));
            logger.Warn($"Skipping {objectDescription}: {(unusableNames.Count == 1 ? "the name" : "the names")} {quotedUnusableNames} can't safely be placed in a maintenance statement (a schema, table or index name may hold only the unaccented letters A-Z and a-z, digits, underscores and hyphens, and must begin with a letter or underscore). Rename each table or index whose name is quoted for the adapter to maintain it, or maintain it yourself.");
            return false;
        }

        /// <summary>
        /// Executes the database partition function if it is due - at startup, and then as <see cref="DatabasePartitioningSchedule.IsDue"/> decides.
        /// <para>
        /// The run at startup and the periodic run fail differently, deliberately. At startup the other services are waiting for this one and have written nothing yet, and partitions must exist before they do, so a failure there still reaches the service's last-resort handler, which logs at Fatal and stops the adapter. The periodic run happens while the adapter is running, under the maintenance pause, with the partitions created by the previous run still in place. A failure there is logged, returned as a record whose Success is false, and does NOT stop the iteration: the other services are released from the pause, and the run is attempted again after <see cref="DatabasePartitioningSchedule.RetryDelayMinutesAfterFailure"/> minutes - until the partitions created by the last successful run are about to run out, when the adapter stops after all (see <see cref="ThrowIfPartitionsNearlyExhausted"/>). Nothing used to catch a failure of the periodic run, so it stopped the adapter exactly as a failure at startup does.
        /// </para>
        /// <para>
        /// The periodic run waits for the other services to pause at most <see cref="ServicesWaitLimitMinutesForPartitionRun"/> minutes. If they haven't paused by then, the run fails in the same way without calling the partition function: it is logged at Error, recorded as failed, the services that did pause are released, and the run is attempted again after <see cref="DatabasePartitioningSchedule.RetryDelayMinutesAfterFailure"/> minutes. It used to wait without limit.
        /// </para>
        /// <para>
        /// On PostgreSQL, the run creates the partitions in batches. One call of the partition function creates at most <see cref="PG_MaxPartitionsToCreatePerCall"/> partitions, in whole periods, and reports whether more remain; the run calls it again until none do. Each call is a statement of its own on a standalone connection, and so its own transaction, which releases its locks when it ends. A transaction keeps every lock it takes until it ends, and creating a partition takes several entries in PostgreSQL's shared lock table, which every database on the server shares and whose size is fixed when the server starts: creating every partition in one transaction - after a long outage, or a daily database's first run - could need more entries than the server has, and fail with "out of shared memory". Each call goes through the run's retry policy and repository as the run's one statement did before, so the periodic run's single attempt at the longest timeout is per call, and a failure fails the run as before. The partitions that earlier calls in the run created stay: the next run starts from them. The run fails, rather than call the function forever, if it is still told that more remain after <see cref="MaxPartitionFunctionCallsPerRun"/> calls. On SQL Server, the run is one statement, as before.
        /// </para>
        /// </summary>
        /// <param name="methodCancellationTokenSource">The <see cref="CancellationTokenSource"/>.</param>
        /// <param name="stopToken">The service's stop token: it ends the waits for the other services and the publisher, and the partition run's retries, when the adapter stops. The database commands keep <paramref name="methodCancellationTokenSource"/>.</param>
        /// <returns></returns>
        internal async Task<DbDBMaintenanceLog2> PartitionDatabaseIfNeededAsync(CancellationTokenSource methodCancellationTokenSource, CancellationToken stopToken)
        {
            const string PartitionFunctionSQL_Postgres = @"SELECT public.""spManagePartitions""(@MinDateTimeUTC::timestamp without time zone, @PartitionInterval::text, @MaxPartitionsToCreate::integer) AS ""MorePartitionsRemain"";";
            const string PartitionProcedureSQL_SQLServer = "EXEC [dbo].[spManagePartitions] @MinDateTimeUTC = @MinDateTimeUTC, @PartitionInterval = @PartitionInterval;";

            CancellationToken methodCancellationToken = methodCancellationTokenSource.Token;

            DbDBMaintenanceLog2 dbDBMaintenanceLog2 = null;

            // Partitioning needs to happen regardless of whether Level 1 or Level 2 maintenance are enabled. Otherwise, new data that doesn't fit into any existing partition will be inserted into the default partition, which defeats the purpose of partitioning.
            if (DatabasePartitioningSchedule.IsDue(initialPartitioningOnStartupCompleted, LatestPartitionDbDBMaintenanceLog2, DateTime.UtcNow))
            {
                var isStartupRun = initialPartitioningOnStartupCompleted == false;
                var startTimeUtc = DateTime.UtcNow;
                GcapMaintenancePause publisherPause = null;
                try
                {
                    // With the batch manifest switched on, ask the Cloud Analytics Publisher to pause too: on PostgreSQL the partition function runs DDL on the partitioned tables and moves DEFAULT rows, which the publisher's reads could delay.
                    publisherPause = await BeginPublisherPauseIfEnabledAsync(isStartupRun ? GcapMaintenanceOperation.StartupPartition : GcapMaintenanceOperation.Partition, methodCancellationToken);

                    // On initial application start up, partitioning needs to happen before any other services write data to tables. This is to avoid data being written to the default partition when it should in fact be written to a yet-to-be-created partition (this could occur if other services started before the partitioning function is executed). Since other services all depend on this DatabaseMaintenanceService2 to be running before they start processing, it is necessary to run the initial partitioning logic without waiting for them. On subsequent iterations, wait for the other services to pause before executing database maintenance.
                    bool otherServicesPaused = false;
                    if (isStartupRun)
                    {
                        otherServicesPaused = true;

                        // The publisher may be running already: wait for it, for a bounded time.
                        await WaitForPublisherBeforeStartupPartitionRunAsync(publisherPause, methodCancellationToken, stopToken);
                    }
                    else
                    {
                        // Trigger a pause and wait for the other services to pause - at most ServicesWaitLimitMinutesForPartitionRun - before proceeding with database partition maintenance.
                        otherServicesPaused = await PauseOtherServicesForDatabaseMaintenanceAsync(methodCancellationTokenSource, stopToken, true, publisherPause);
                    }

                    if (otherServicesPaused == false)
                    {
                        // Only the periodic run gets here. Recorded as a failed run, so that it is attempted again after the failed-run
                        // delay, like any other failure, and counts towards the stop when the partitions are about to run out. The
                        // finally below releases the services that did pause, and the publisher's request.
                        logger.Error($"{CurrentClassName} database partition maintenance did not run because other services did not pause within {ServicesWaitLimitMinutesForPartitionRun} minutes; the warning before this one names the services that did not pause. The other services will now resume, and partition maintenance will be attempted again in {DatabasePartitioningSchedule.RetryDelayMinutesAfterFailure} minute(s).");
                        var abandonedAtUtc = DateTime.UtcNow;
                        return new DbDBMaintenanceLog2
                        {
                            DatabaseWriteOperationType = Common.DatabaseWriteOperationType.Insert,
                            MaintenanceTypeId = (short)DBMaintenanceType.Partition.Id,
                            StartTimeUtc = startTimeUtc,
                            EndTimeUtc = abandonedAtUtc,
                            Success = false,
                            RecordLastChangedUtc = abandonedAtUtc
                        };
                    }

                    logger.Info($"Starting database partition maintenance.");

                    // Define parameters for the partition procedure on SQL Server. (PostgreSQL's function takes its own, below.)
                    var parameters = new[]
                    {
                        new 
                        { 
                            MinDateTimeUTC = CurrentDbDBPartitionInfo2.InitialMinDateTimeUTC, 
                            PartitionInterval = CurrentDbDBPartitionInfo2.InitialPartitionInterval 
                        }
                    };

                    // Build the SQL statement to execute the partition function.
                    var sql = adapterContext.ProviderType switch
                    {
                        ConnectionInfo.DataAccessProviderType.PostgreSQL => PartitionFunctionSQL_Postgres,
                        ConnectionInfo.DataAccessProviderType.SQLServer => PartitionProcedureSQL_SQLServer,
                        _ => throw new Exception($"The provider type '{adapterContext.ProviderType}' is not supported.")
                    };

                    startTimeUtc = DateTime.UtcNow;

                    // Execute the partition function. The periodic run is treated as the Level 1 and Level 2 statements are -
                    // one attempt at the longest timeout, and bounded retries of anything but a timeout: it runs under the
                    // pause, and its failure is now recorded rather than fatal. The run at startup keeps the unbounded policy
                    // and the ordinary repository, because its failure still stops the adapter, and bounding the retries
                    // that precede a stop would only make the adapter stop sooner. On PostgreSQL, each call of the function -
                    // one batch of partitions, in a transaction of its own - is treated so.
                    var partitionRetryPolicy = isStartupRun ? asyncRetryPolicyForDatabaseTransactions : asyncRetryPolicyForMaintenanceStatements;
                    if (adapterContext.ProviderType == ConnectionInfo.DataAccessProviderType.PostgreSQL)
                    {
                        // ONE parameter object, not the array that ExecuteAsync takes: a query refuses a sequence of
                        // parameter objects, which ExecuteAsync runs its statement once for each element of.
                        var functionParameters = new
                        {
                            MinDateTimeUTC = CurrentDbDBPartitionInfo2.InitialMinDateTimeUTC,
                            PartitionInterval = CurrentDbDBPartitionInfo2.InitialPartitionInterval,
                            MaxPartitionsToCreate = PG_MaxPartitionsToCreatePerCall
                        };
                        var functionRepo = isStartupRun ? partitionFunctionRepo : partitionFunctionMaintenanceStatementRepo;

                        // Call the function until it reports that no partitions remain to be created. A retried call is
                        // safe even if the attempt before it committed: each table starts from its newest partition.
                        var callNumber = 0;
                        var morePartitionsRemain = true;
                        while (morePartitionsRemain)
                        {
                            callNumber++;
                            await partitionRetryPolicy.ExecuteAsync(async (pollyContext, _) =>
                            {
                                try
                                {
                                    var functionResults = await functionRepo.QueryAsync(sql, functionParameters, methodCancellationTokenSource, true, adapterContext);
                                    morePartitionsRemain = functionResults.Single().MorePartitionsRemain;
                                }
                                catch (Exception ex) when (!AdapterStopTokens.IsStop(ex, stopToken, adapterStopTokens))
                                {
                                    exceptionHelper.LogException(ex, NLogLogLevelName.Error, DefaultErrorMessagePrefix);
                                    throw;
                                }
                            }, new Context(), stopToken);

                            if (morePartitionsRemain)
                            {
                                // Outside the retry policy, so that it is not retried.
                                if (callNumber >= MaxPartitionFunctionCallsPerRun)
                                {
                                    throw new Exception($"The partition function still reported that partitions remain to be created after {callNumber} calls in one partition run. Each call creates at least one period's partitions, so the function is not working as expected; the run stops rather than call it again.");
                                }

                                logger.Info($"Database partition maintenance: call {callNumber} of the partition function created a batch of partitions, and more remain. Calling it again.");

                                // Start no further call once the adapter is stopping. The partitions created so far stay.
                                stopToken.ThrowIfCancellationRequested();
                            }
                        }
                    }
                    else
                    {
                        var partitionRepo = isStartupRun ? dbDBMaintenanceLog2Repo : maintenanceStatementRepo;
                        await partitionRetryPolicy.ExecuteAsync(async (pollyContext, _) =>
                        {
                            try
                            {
                                await partitionRepo.ExecuteAsync(sql, parameters, methodCancellationTokenSource, true, adapterContext);
                            }
                            catch (Exception ex) when (!AdapterStopTokens.IsStop(ex, stopToken, adapterStopTokens))
                            {
                                exceptionHelper.LogException(ex, NLogLogLevelName.Error, DefaultErrorMessagePrefix);
                                throw;
                            }
                        }, new Context(), stopToken);
                    }

                    logger.Info($"Database partition maintenance completed successfully.");

                    // Create a new DbDBMaintenanceLog2 record for the partition maintenance.
                    dbDBMaintenanceLog2 = new DbDBMaintenanceLog2
                    {
                        DatabaseWriteOperationType = Common.DatabaseWriteOperationType.Insert,
                        MaintenanceTypeId = (short)DBMaintenanceType.Partition.Id,
                        StartTimeUtc = startTimeUtc,
                        EndTimeUtc = DateTime.UtcNow,
                        Success = true,
                        RecordLastChangedUtc = DateTime.UtcNow
                    };

                    // Mark initial partitioning as complete so that subsequent iterations will pause other services before executing maintenance and will also run Level 1 and Level 2 maintenance.
                    initialPartitioningOnStartupCompleted = true;
                    latestSuccessfulPartitionRunStartTimeUtc = startTimeUtc;

                    methodCancellationToken.ThrowIfCancellationRequested();
                }
                catch (Exception ex) when (isStartupRun == false && ex is not OperationCanceledException && ex is not AdapterDatabaseConnectionException)
                {
                    // Only the PERIODIC run is caught - see this method's summary. A failure at startup propagates, as it
                    // always has, and stops the adapter before any other service writes.
                    exceptionHelper.LogException(ex, NLogLogLevelName.Error, $"{CurrentClassName} database partition maintenance failed. The other services will now resume, and partition maintenance will be attempted again in {DatabasePartitioningSchedule.RetryDelayMinutesAfterFailure} minute(s)");

                    // Record the failed run. Its EndTimeUtc is what DatabasePartitioningSchedule measures the retry delay from.
                    var failedRunEndTimeUtc = DateTime.UtcNow;
                    dbDBMaintenanceLog2 = new DbDBMaintenanceLog2
                    {
                        DatabaseWriteOperationType = Common.DatabaseWriteOperationType.Insert,
                        MaintenanceTypeId = (short)DBMaintenanceType.Partition.Id,
                        StartTimeUtc = startTimeUtc,
                        EndTimeUtc = failedRunEndTimeUtc,
                        Success = false,
                        RecordLastChangedUtc = failedRunEndTimeUtc
                    };
                }
                finally
                {
                    // Reset the state machine to normal so that other services can resume opertaion.
                    stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);

                    // Release the Cloud Analytics Publisher's pause, if it was asked to pause.
                    if (publisherPause != null)
                    {
                        await publisherPause.ReleaseAsync();
                    }
                }
            }

            return dbDBMaintenanceLog2;
        }

        /// <summary>
        /// The Cloud Analytics Publisher batch manifest's safety net: with the batch manifest switched on, at most once every <see cref="GcapManifestPurgeSchedule.IntervalMinutes"/> minutes, purges the manifest rows that nothing has consumed for <see cref="IAdapterConfiguration.ManifestMaxAgeDays"/>, recording what they covered in gcap.PurgeSummary so that the publisher can repair the gap, and logs a warning naming each stream. The publisher consumes within minutes, so in normal operation this finds nothing. A failure is logged as a warning and the next check is a full interval later; it never stops the iteration. With the switch off, it does nothing. Call it outside the maintenance pause.
        /// </summary>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
        /// <returns></returns>
        internal async Task PurgeExpiredManifestRowsIfDueAsync(CancellationToken cancellationToken)
        {
            if (adapterConfiguration.EnableBatchManifest != true || GcapManifestPurgeSchedule.IsDue(lastManifestPurgeCheckUtc, DateTime.UtcNow) == false)
            {
                return;
            }
            lastManifestPurgeCheckUtc = DateTime.UtcNow;

            try
            {
                var purgeSummaries = await gcapManifestPurger.PurgeExpiredAsync(adapterConfiguration.ManifestMaxAgeDays, cancellationToken);
                if (purgeSummaries.Count != 0)
                {
                    var purgedStreams = purgeSummaries
                        .GroupBy(purgeSummary => purgeSummary.TableName)
                        .Select(stream => $"{stream.Key}: {stream.Sum(purgeSummary => purgeSummary.BatchCount)} batch(es) of {stream.Sum(purgeSummary => purgeSummary.RecordCountTotal)} row(s)");
                    logger.Warn($"{CurrentClassName}: the Cloud Analytics Publisher's batch manifest held rows that nothing had consumed for more than {adapterConfiguration.ManifestMaxAgeDays} day(s), so they were purged, and what they covered was recorded for the publisher to repair. {string.Join("; ", purgedStreams)}.");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.Warn($"{CurrentClassName}: could not purge the Cloud Analytics Publisher's expired batch manifest rows; the next attempt is in {GcapManifestPurgeSchedule.IntervalMinutes} minutes. {ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>
        /// Stops the adapter, as a failed partition run at startup does, once the partitions created by the latest successful partition run are about to run out - see <see cref="DatabasePartitioningSchedule.ArePartitionsNearlyExhausted"/>.
        /// <para>
        /// A periodic partition run that fails lets the adapter carry on, and the run is attempted again. A run whose other services do not pause within <see cref="ServicesWaitLimitMinutesForPartitionRun"/> minutes is recorded as failed too, so a service that never pauses also ends here rather than holding the others paused indefinitely. This is what stops a cause that persists from carrying the adapter past the end of its partitions, after which every new record would land in the DEFAULT partition on PostgreSQL, or in the last, open-ended partition on SQL Server, and would have to be moved when its partition was eventually created.
        /// </para>
        /// </summary>
        void ThrowIfPartitionsNearlyExhausted()
        {
            if (latestSuccessfulPartitionRunStartTimeUtc == null
                || DatabasePartitioningSchedule.ArePartitionsNearlyExhausted(latestSuccessfulPartitionRunStartTimeUtc.Value, DateTime.UtcNow) == false)
            {
                return;
            }

            var partitionsEndUtc = DatabasePartitioningSchedule.GetPartitionsEndUtc(latestSuccessfulPartitionRunStartTimeUtc.Value);
            throw new Exception($"{CurrentClassName} is stopping the adapter: database partition maintenance has not succeeded since {latestSuccessfulPartitionRunStartTimeUtc.Value:yyyy-MM-dd HH:mm:ss} UTC, and the partitions that run created end at {partitionsEndUtc:yyyy-MM-dd HH:mm:ss} UTC, less than {DatabasePartitioningSchedule.StopMarginDays} days from now. Records dated after that would land outside the partitions - in the DEFAULT partition on PostgreSQL, or in the last, open-ended partition on SQL Server - and each would have to be moved later. Correct the cause given by the failed attempts logged at Error, then start the adapter again: partition maintenance runs at startup.");
        }

        /// <summary>
        /// With the batch manifest switched on, begins the Cloud Analytics Publisher's side of a maintenance run's pause: reads whether a publisher is present, writes the request that it pause, and keeps the request refreshed until <see cref="GcapMaintenancePause.ReleaseAsync"/>, which the run calls in its finally. Every handshake write is best effort, so this never changes the run's outcome. With the switch off, it does nothing and returns null.
        /// </summary>
        /// <param name="operation">The run, one of <see cref="GcapMaintenanceOperation"/>'s values.</param>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
        /// <returns>The publisher's pause for the run, or null with the switch off.</returns>
        internal async Task<GcapMaintenancePause> BeginPublisherPauseIfEnabledAsync(string operation, CancellationToken cancellationToken)
        {
            if (adapterConfiguration.EnableBatchManifest != true)
            {
                return null;
            }
            return await GcapMaintenancePause.BeginAsync(gcapMaintenanceRequestStore, operation, adapterEnvironment.AdapterMachineName, PublisherRequestRefreshInterval, cancellationToken);
        }

        /// <summary>
        /// Before the partition run at startup, waits for the Cloud Analytics Publisher, if one is present, to pause - at most <see cref="WaitTimeoutForPausingOtherServices"/>, then the run proceeds anyway with a warning, because partitions must exist before the other services write. The other services haven't started yet, so there are none to pause. Does nothing when <paramref name="publisherPause"/> is null (the batch manifest switched off).
        /// </summary>
        /// <param name="publisherPause">The publisher's pause for the run, or null.</param>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
        /// <param name="stopToken">The service's stop token: it ends the wait when the adapter stops. The database commands keep <paramref name="cancellationToken"/>, which goes to the publisher's reads.</param>
        /// <returns></returns>
        internal async Task WaitForPublisherBeforeStartupPartitionRunAsync(GcapMaintenancePause publisherPause, CancellationToken cancellationToken, CancellationToken stopToken)
        {
            if (publisherPause == null || publisherPause.IsWaitingForPublisher == false)
            {
                return;
            }

            logger.Info($"{nameof(DatabaseMaintenanceService2)} waiting up to {WaitTimeoutMinutesForPausingOtherServices} minutes for {publisherPause.PublisherDescription} to pause before the partition run at startup...");
            var waitExpiryTimeUtc = DateTime.UtcNow + WaitTimeoutForPausingOtherServices;
            while (await publisherPause.IsPublisherPausedAsync(cancellationToken) == false)
            {
                stopToken.ThrowIfCancellationRequested();
                if (DateTime.UtcNow > waitExpiryTimeUtc)
                {
                    logger.Warn($"{nameof(DatabaseMaintenanceService2)} stopped waiting for {publisherPause.PublisherDescription} to pause after {WaitTimeoutMinutesForPausingOtherServices} minutes: it keeps its heartbeat but hasn't acknowledged the request. The partition run at startup proceeds anyway, because partitions must exist before the other services write; its request stays in place until the run ends, so the publisher still pauses if it acknowledges late.");
                    publisherPause.StopWaiting();
                    return;
                }
                await Task.Delay(PauseCheckInterval, stopToken);
            }
        }

        /// <summary>
        /// Waits for other services to pause before proceeding with database maintenance - and, with the batch manifest switched on, for the Cloud Analytics Publisher, through <paramref name="publisherPause"/>.
        /// </summary>
        /// <param name="methodCancellationTokenSource">The <see cref="CancellationTokenSource"/>.</param>
        /// <param name="stopToken">The service's stop token: it ends the wait when the adapter stops. The database commands keep <paramref name="methodCancellationTokenSource"/>, which also goes to the publisher's reads.</param>
        /// <param name="isPeriodicPartitionRun">If true - the periodic partition run - waits for other services to pause at most <see cref="ServicesWaitLimitMinutesForPartitionRun"/>, logging a warning that names them past it, and for the publisher at most <see cref="PublisherWaitCapMinutesForPartitionRun"/>: past that, a warning names the publisher's machine and the wait ends once the other services have paused. Otherwise - Level 2 - respects <see cref="WaitTimeoutMinutesForPausingOtherServices"/> for both.</param>
        /// <param name="publisherPause">The Cloud Analytics Publisher's pause for the run, or null with the batch manifest switched off.</param>
        /// <returns>True once the other services, and the publisher, have paused; false if they did not within the wait, in which case the pause has already been released.</returns>
        internal async Task<bool> PauseOtherServicesForDatabaseMaintenanceAsync(CancellationTokenSource methodCancellationTokenSource, CancellationToken stopToken, bool isPeriodicPartitionRun = false, GcapMaintenancePause publisherPause = null)
        {
            CancellationToken methodCancellationToken = methodCancellationTokenSource.Token;

            // Change the StateMachine state and reason to trigger other services to pause.
            logger.Info($"{nameof(DatabaseMaintenanceService2)} pausing other services for database maintenance...");
            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);

            var servicesWaitMinutes = isPeriodicPartitionRun ? ServicesWaitLimitMinutesForPartitionRun : WaitTimeoutMinutesForPausingOtherServices;
            var pauseRequestExpiryTimeUtc = DateTime.UtcNow + (isPeriodicPartitionRun ? ServicesWaitLimitForPartitionRun : WaitTimeoutForPausingOtherServices);
            var publisherWaitExpiryTimeUtc = DateTime.UtcNow + PublisherWaitCapForPartitionRun;
            var publisherPaused = publisherPause == null;
            while (true)
            {
                await Task.Delay(PauseCheckInterval, stopToken);

                var servicesNotYetRegistered = stateMachine.GetServicesNotYetRegistered();
                var servicesNotYetPaused = stateMachine.GetServicesNotYetPausedForDbMaintenance();
                if (publisherPaused == false)
                {
                    publisherPaused = await publisherPause.IsPublisherPausedAsync(methodCancellationToken);
                }

                // The periodic partition run waits for the publisher for a bounded time only.
                if (publisherPaused == false && isPeriodicPartitionRun && DateTime.UtcNow > publisherWaitExpiryTimeUtc)
                {
                    logger.Warn($"{nameof(DatabaseMaintenanceService2)} stopped waiting for {publisherPause.PublisherDescription} to pause after {PublisherWaitCapMinutesForPartitionRun} minutes: it keeps its heartbeat but hasn't acknowledged the request. The partition run proceeds once the other services have paused; its request stays in place until the run ends, so the publisher still pauses if it acknowledges late.");
                    publisherPause.StopWaiting();
                    publisherPaused = true;
                }

                if (servicesNotYetPaused == string.Empty && publisherPaused)
                {
                    return true;
                }

                var notYetPaused = publisherPaused ? servicesNotYetPaused : servicesNotYetPaused == string.Empty ? publisherPause.PublisherDescription : $"{servicesNotYetPaused}, {publisherPause.PublisherDescription}";

                // Abort if other services have not paused within the timeout period and switch state back to normal so that paused services can resume operation.
                if (DateTime.UtcNow > pauseRequestExpiryTimeUtc)
                {
                    stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                    var message = $"{nameof(DatabaseMaintenanceService2)} stopped waiting for other services to pause because the following services failed to pause within the allowed time of {servicesWaitMinutes} minutes: {notYetPaused}.";
                    if (servicesNotYetRegistered != string.Empty)
                    {
                        message += $" Note: the following services have not yet registered as being operational: {servicesNotYetRegistered}.";
                    }
                    if (isPeriodicPartitionRun)
                    {
                        // A warning, not information: the partition run's failure, logged next, refers to it for the services' names.
                        logger.Warn(message);
                    }
                    else
                    {
                        logger.Info(message);
                    }
                    return false;
                }
                else
                {
                    var message = $"{nameof(DatabaseMaintenanceService2)} waiting for the following services to pause: {notYetPaused}";
                    if (servicesNotYetRegistered != string.Empty)
                    {
                        message += $" Note: the following services have not yet registered as being operational: {servicesNotYetRegistered}.";
                    }
                    logger.Info(message);
                }

                stopToken.ThrowIfCancellationRequested();
            }
        }

        /// <summary>
        /// Reads every row of one of the Level 1 or Level 2 maintenance views.
        /// <para>
        /// The read is given the iteration's own token source, which has no deadline, and is bounded by its command timeout alone. <see cref="IBaseRepository{T}.GetAllAsync"/> checks the token it is given only once the read has finished, and each read used to be given a new token source that expired after TimeoutSecondsForDatabaseTasks. The view repositories now allow their one attempt the longest timeout there is, so with that token a read taking longer than TimeoutSecondsForDatabaseTasks would throw an <see cref="OperationCanceledException"/> after it had SUCCEEDED - and that exception ends this service. On SQL Server the same could already happen when a retry completed a read whose first attempt had timed out. A maintenance view is the kind of read that runs long: the SQL Server Level 2 view reads every index in the schema, and the PostgreSQL one calls pgstattuple on each index its estimate from the catalog can't rule out.
        /// </para>
        /// </summary>
        /// <typeparam name="T">The model type of the view's rows.</typeparam>
        /// <param name="viewRepo">The repository for the view.</param>
        /// <param name="methodCancellationTokenSource">The <see cref="CancellationTokenSource"/>.</param>
        /// <param name="stopToken">The service's stop token: it ends the read's retries when the adapter stops. The database commands keep <paramref name="methodCancellationTokenSource"/>.</param>
        /// <returns>The rows of the view.</returns>
        async Task<List<T>> ReadMaintenanceViewAsync<T>(IBaseRepository<T> viewRepo, CancellationTokenSource methodCancellationTokenSource, CancellationToken stopToken) where T : class
        {
            var rows = new List<T>();
            await asyncRetryPolicyForMaintenanceStatements.ExecuteAsync(async (pollyContext, _) =>
            {
                using (var uow = adapterContext.CreateUnitOfWork(adapterContext.Database))
                {
                    rows = (List<T>)await viewRepo.GetAllAsync(methodCancellationTokenSource);
                }
            }, new Context(), stopToken);
            return rows;
        }

        /// <summary>
        /// Rebuilds the SQL Server index identified in the <paramref name="dbvwStatForLevel2DBMaintenance_MSSQL"/>.
        /// </summary>
        /// <param name="dbvwStatForLevel2DBMaintenance_MSSQL">The <see cref="DbvwStatForLevel2DBMaintenance_MSSQL"/> from which the <see cref="DbvwStatForLevel2DBMaintenance_MSSQL.SchemaName"/>, <see cref="DbvwStatForLevel2DBMaintenance_MSSQL.TableName"/> and <see cref="DbvwStatForLevel2DBMaintenance_MSSQL.IndexName"/> will be used when generating the SQL statement to rebuild the index.</param>
        /// <param name="methodCancellationTokenSource">The <see cref="CancellationTokenSource"/>.</param>
        /// <param name="stopToken">The service's stop token: it ends the statement's retries when the adapter stops. The database commands keep <paramref name="methodCancellationTokenSource"/>.</param>
        /// <returns></returns>
        /// <exception cref="Exception"></exception>
        public async Task RebuildMSSQLIndexAsync(DbvwStatForLevel2DBMaintenance_MSSQL dbvwStatForLevel2DBMaintenance_MSSQL, CancellationTokenSource methodCancellationTokenSource, CancellationToken stopToken)
        {
            CancellationToken methodCancellationToken = methodCancellationTokenSource.Token;

            // Ensure that the provider type is SQLServer.
            if (adapterContext.ProviderType != ConnectionInfo.DataAccessProviderType.SQLServer)
            {
                throw new Exception($"The provider type '{adapterContext.ProviderType}' is not supported.");
            }

            // Validate identifiers for the schema, table and index names.
            if (!stringHelper.IsValidIdentifierForDatabaseObject(dbvwStatForLevel2DBMaintenance_MSSQL.SchemaName) || !stringHelper.IsValidIdentifierForDatabaseObject(dbvwStatForLevel2DBMaintenance_MSSQL.TableName) || !stringHelper.IsValidIdentifierForDatabaseObject(dbvwStatForLevel2DBMaintenance_MSSQL.IndexName))
            {
                throw new Exception($"The schema name '{dbvwStatForLevel2DBMaintenance_MSSQL.SchemaName}' and/or table name '{dbvwStatForLevel2DBMaintenance_MSSQL.TableName}' and/or index name '{dbvwStatForLevel2DBMaintenance_MSSQL.IndexName}' are not valid identifiers for a database object.");
            }

            // Build the SQL statement.
            var sql = $"ALTER INDEX [{dbvwStatForLevel2DBMaintenance_MSSQL.IndexName}] ON [{dbvwStatForLevel2DBMaintenance_MSSQL.SchemaName}].[{dbvwStatForLevel2DBMaintenance_MSSQL.TableName}] REBUILD;";

            // Execute the function.
            var startTimeUtc = DateTime.UtcNow;
            await asyncRetryPolicyForMaintenanceStatements.ExecuteAsync(async (pollyContext, _) =>
            {
                try
                {
                    await maintenanceStatementRepo.ExecuteAsync(sql, null, methodCancellationTokenSource, true, adapterContext);
                }
                catch (Exception ex) when (!AdapterStopTokens.IsStop(ex, stopToken, adapterStopTokens))
                {
                    exceptionHelper.LogException(ex, NLogLogLevelName.Error, DefaultErrorMessagePrefix);
                    throw;
                }
            }, new Context(), stopToken);
            var duration = DateTime.UtcNow - startTimeUtc;

            logger.Info($"Rebuilt index {dbvwStatForLevel2DBMaintenance_MSSQL.IndexName} on table {dbvwStatForLevel2DBMaintenance_MSSQL.SchemaName}.{dbvwStatForLevel2DBMaintenance_MSSQL.TableName} in {duration.TotalSeconds} seconds.");

            methodCancellationToken.ThrowIfCancellationRequested();
        }

        /// <summary>
        /// Rebuilds the SQL Server index partition identified in the <paramref name="dbvwStatForLevel2DBMaintenance_MSSQL"/>.
        /// </summary>
        /// <param name="dbvwStatForLevel2DBMaintenance_MSSQL">The <see cref="DbvwStatForLevel2DBMaintenance_MSSQL"/> from which the <see cref="DbvwStatForLevel2DBMaintenance_MSSQL.SchemaName"/>, <see cref="DbvwStatForLevel2DBMaintenance_MSSQL.TableName"/>, <see cref="DbvwStatForLevel2DBMaintenance_MSSQL.IndexName"/> and <see cref="DbvwStatForLevel2DBMaintenance_MSSQL.PartitionNumber"/> will be used when generating the SQL statement to rebuild the index partition.</param>
        /// <param name="methodCancellationTokenSource">The <see cref="CancellationTokenSource"/>.</param>
        /// <param name="stopToken">The service's stop token: it ends the statement's retries when the adapter stops. The database commands keep <paramref name="methodCancellationTokenSource"/>.</param>
        /// <returns></returns>
        /// <exception cref="Exception"></exception>
        public async Task RebuildMSSQLIndexPartitionAsync(DbvwStatForLevel2DBMaintenance_MSSQL dbvwStatForLevel2DBMaintenance_MSSQL, CancellationTokenSource methodCancellationTokenSource, CancellationToken stopToken)
        {
            CancellationToken methodCancellationToken = methodCancellationTokenSource.Token;

            // Ensure that the provider type is SQLServer.
            if (adapterContext.ProviderType != ConnectionInfo.DataAccessProviderType.SQLServer)
            {
                throw new Exception($"The provider type '{adapterContext.ProviderType}' is not supported.");
            }

            // Validate identifiers for the schema, table and index names.
            if (!stringHelper.IsValidIdentifierForDatabaseObject(dbvwStatForLevel2DBMaintenance_MSSQL.SchemaName) || !stringHelper.IsValidIdentifierForDatabaseObject(dbvwStatForLevel2DBMaintenance_MSSQL.TableName) || !stringHelper.IsValidIdentifierForDatabaseObject(dbvwStatForLevel2DBMaintenance_MSSQL.IndexName))
            {
                throw new Exception($"The schema name '{dbvwStatForLevel2DBMaintenance_MSSQL.SchemaName}' and/or table name '{dbvwStatForLevel2DBMaintenance_MSSQL.TableName}' and/or index name '{dbvwStatForLevel2DBMaintenance_MSSQL.IndexName}' are not valid identifiers for a database object.");
            }

            // Build the SQL statement.
            var sql = "";
            if (dbvwStatForLevel2DBMaintenance_MSSQL.TotalPartitions == 1)
            {
                // If there is only one partition, rebuild the entire index.
                sql = $"ALTER INDEX [{dbvwStatForLevel2DBMaintenance_MSSQL.IndexName}] ON [{dbvwStatForLevel2DBMaintenance_MSSQL.SchemaName}].[{dbvwStatForLevel2DBMaintenance_MSSQL.TableName}] REBUILD;";
            }
            else
            {
                // If there are multiple partitions, rebuild the specified partition.
                sql = $"ALTER INDEX [{dbvwStatForLevel2DBMaintenance_MSSQL.IndexName}] ON [{dbvwStatForLevel2DBMaintenance_MSSQL.SchemaName}].[{dbvwStatForLevel2DBMaintenance_MSSQL.TableName}] REBUILD PARTITION = {dbvwStatForLevel2DBMaintenance_MSSQL.PartitionNumber};";
            }

            // Execute the function.
            var startTimeUtc = DateTime.UtcNow;
            await asyncRetryPolicyForMaintenanceStatements.ExecuteAsync(async (pollyContext, _) =>
            {
                try
                {
                    await maintenanceStatementRepo.ExecuteAsync(sql, null, methodCancellationTokenSource, true, adapterContext);
                }
                catch (Exception ex) when (!AdapterStopTokens.IsStop(ex, stopToken, adapterStopTokens))
                {
                    exceptionHelper.LogException(ex, NLogLogLevelName.Error, DefaultErrorMessagePrefix);
                    throw;
                }
            }, new Context(), stopToken);
            var duration = DateTime.UtcNow - startTimeUtc;

            if (dbvwStatForLevel2DBMaintenance_MSSQL.TotalPartitions == 1)
            {
                logger.Info($"Rebuilt index {dbvwStatForLevel2DBMaintenance_MSSQL.IndexName} on table {dbvwStatForLevel2DBMaintenance_MSSQL.SchemaName}.{dbvwStatForLevel2DBMaintenance_MSSQL.TableName} in {duration.TotalSeconds} seconds.");
            }
            else
            {
                logger.Info($"Rebuilt index {dbvwStatForLevel2DBMaintenance_MSSQL.IndexName} partition {dbvwStatForLevel2DBMaintenance_MSSQL.PartitionNumber} on table {dbvwStatForLevel2DBMaintenance_MSSQL.SchemaName}.{dbvwStatForLevel2DBMaintenance_MSSQL.TableName} in {duration.TotalSeconds} seconds.");
            }

            methodCancellationToken.ThrowIfCancellationRequested();
        }

        /// <summary>
        /// Executes a REINDEX command on the PostgreSQL index identified in the <paramref name="dbvwStatForLevel2DBMaintenance_PG"/>.
        /// </summary>
        /// <param name="dbvwStatForLevel2DBMaintenance_PG">The <see cref="DbvwStatForLevel2DBMaintenance_PG"/> from which the <see cref="DbvwStatForLevel2DBMaintenance_PG.SchemaName"/> and <see cref="DbvwStatForLevel2DBMaintenance_PG.IndexName"/> will be used when generating the REINDEX SQL statement.</param>
        /// <param name="methodCancellationTokenSource">The <see cref="CancellationTokenSource"/>.</param>
        /// <param name="stopToken">The service's stop token: it ends the statement's retries when the adapter stops. The database commands keep <paramref name="methodCancellationTokenSource"/>.</param>
        /// <returns></returns>
        /// <exception cref="Exception"></exception>
        public async Task ReindexPostgresIndexAsync(DbvwStatForLevel2DBMaintenance_PG dbvwStatForLevel2DBMaintenance_PG, CancellationTokenSource methodCancellationTokenSource, CancellationToken stopToken)
        {
            CancellationToken methodCancellationToken = methodCancellationTokenSource.Token;

            // Ensure that the provider type is PostgreSQL.
            if (adapterContext.ProviderType != ConnectionInfo.DataAccessProviderType.PostgreSQL)
            {
                throw new Exception($"The provider type '{adapterContext.ProviderType}' is not supported.");
            }

            // Validate identifiers for the schema and table names.
            if (!stringHelper.IsValidIdentifierForDatabaseObject(dbvwStatForLevel2DBMaintenance_PG.SchemaName) || !stringHelper.IsValidIdentifierForDatabaseObject(dbvwStatForLevel2DBMaintenance_PG.IndexName))
            {
                throw new Exception($"The schema name '{dbvwStatForLevel2DBMaintenance_PG.SchemaName}' and/or index name '{dbvwStatForLevel2DBMaintenance_PG.IndexName}' are not valid identifiers for a database object.");
            }

            // Build the SQL statement.
            var sql = $"REINDEX INDEX \"{dbvwStatForLevel2DBMaintenance_PG.SchemaName}\".\"{dbvwStatForLevel2DBMaintenance_PG.IndexName}\";";

            // Execute the function.
            var startTimeUtc = DateTime.UtcNow;
            await asyncRetryPolicyForMaintenanceStatements.ExecuteAsync(async (pollyContext, _) =>
            {
                try
                {
                    await maintenanceStatementRepo.ExecuteAsync(sql, null, methodCancellationTokenSource, true, adapterContext);
                }
                catch (Exception ex) when (!AdapterStopTokens.IsStop(ex, stopToken, adapterStopTokens))
                {
                    exceptionHelper.LogException(ex, NLogLogLevelName.Error, DefaultErrorMessagePrefix);
                    throw;
                }
            }, new Context(), stopToken);
            var duration = DateTime.UtcNow - startTimeUtc;

            logger.Info($"Reindexed index {dbvwStatForLevel2DBMaintenance_PG.SchemaName}.{dbvwStatForLevel2DBMaintenance_PG.IndexName} in {duration.TotalSeconds} seconds.");

            methodCancellationToken.ThrowIfCancellationRequested();
        }

        /// <summary>
        /// Reorganizes the SQL Server index partition identified in the <paramref name="dbvwStatForLevel2DBMaintenance_MSSQL"/>.
        /// </summary>
        /// <param name="dbvwStatForLevel2DBMaintenance_MSSQL">The <see cref="DbvwStatForLevel2DBMaintenance_MSSQL"/> from which the <see cref="DbvwStatForLevel2DBMaintenance_MSSQL.SchemaName"/>, <see cref="DbvwStatForLevel2DBMaintenance_MSSQL.TableName"/>, <see cref="DbvwStatForLevel2DBMaintenance_MSSQL.IndexName"/> and <see cref="DbvwStatForLevel2DBMaintenance_MSSQL.PartitionNumber"/> will be used when generating the SQL statement to reorganize the index partition.</param>
        /// <param name="methodCancellationTokenSource">The <see cref="CancellationTokenSource"/>.</param>
        /// <param name="stopToken">The service's stop token: it ends the statement's retries when the adapter stops. The database commands keep <paramref name="methodCancellationTokenSource"/>.</param>
        /// <returns></returns>
        /// <exception cref="Exception"></exception>
        public async Task ReorganizeMSSQLIndexPartitionAsync(DbvwStatForLevel2DBMaintenance_MSSQL dbvwStatForLevel2DBMaintenance_MSSQL, CancellationTokenSource methodCancellationTokenSource, CancellationToken stopToken)
        {
            CancellationToken methodCancellationToken = methodCancellationTokenSource.Token;

            // Ensure that the provider type is SQLServer.
            if (adapterContext.ProviderType != ConnectionInfo.DataAccessProviderType.SQLServer)
            {
                throw new Exception($"The provider type '{adapterContext.ProviderType}' is not supported.");
            }

            // Validate identifiers for the schema, table and index names.
            if (!stringHelper.IsValidIdentifierForDatabaseObject(dbvwStatForLevel2DBMaintenance_MSSQL.SchemaName) || !stringHelper.IsValidIdentifierForDatabaseObject(dbvwStatForLevel2DBMaintenance_MSSQL.TableName) || !stringHelper.IsValidIdentifierForDatabaseObject(dbvwStatForLevel2DBMaintenance_MSSQL.IndexName))
            {
                throw new Exception($"The schema name '{dbvwStatForLevel2DBMaintenance_MSSQL.SchemaName}' and/or table name '{dbvwStatForLevel2DBMaintenance_MSSQL.TableName}' and/or index name '{dbvwStatForLevel2DBMaintenance_MSSQL.IndexName}' are not valid identifiers for a database object.");
            }

            // Build the SQL statement.
            var sql = "";
            if (dbvwStatForLevel2DBMaintenance_MSSQL.TotalPartitions == 1)
            {
                // If there is only one partition, reorganize the entire index.
                sql = $"ALTER INDEX [{dbvwStatForLevel2DBMaintenance_MSSQL.IndexName}] ON [{dbvwStatForLevel2DBMaintenance_MSSQL.SchemaName}].[{dbvwStatForLevel2DBMaintenance_MSSQL.TableName}] REORGANIZE;";
            }
            else
            {
                // If there are multiple partitions, reorganize the specified partition.
                sql = $"ALTER INDEX [{dbvwStatForLevel2DBMaintenance_MSSQL.IndexName}] ON [{dbvwStatForLevel2DBMaintenance_MSSQL.SchemaName}].[{dbvwStatForLevel2DBMaintenance_MSSQL.TableName}] REORGANIZE PARTITION = {dbvwStatForLevel2DBMaintenance_MSSQL.PartitionNumber};";
            }

            // Execute the function.
            var startTimeUtc = DateTime.UtcNow;
            await asyncRetryPolicyForMaintenanceStatements.ExecuteAsync(async (pollyContext, _) =>
            {
                try
                {
                    await maintenanceStatementRepo.ExecuteAsync(sql, null, methodCancellationTokenSource, true, adapterContext);
                }
                catch (Exception ex) when (!AdapterStopTokens.IsStop(ex, stopToken, adapterStopTokens))
                {
                    exceptionHelper.LogException(ex, NLogLogLevelName.Error, DefaultErrorMessagePrefix);
                    throw;
                }
            }, new Context(), stopToken);
            var duration = DateTime.UtcNow - startTimeUtc;

            logger.Info($"Reorganized index {dbvwStatForLevel2DBMaintenance_MSSQL.IndexName} partition {dbvwStatForLevel2DBMaintenance_MSSQL.PartitionNumber} on table {dbvwStatForLevel2DBMaintenance_MSSQL.SchemaName}.{dbvwStatForLevel2DBMaintenance_MSSQL.TableName} in {duration.TotalSeconds} seconds.");

            methodCancellationToken.ThrowIfCancellationRequested();
        }

        /// <summary>
        /// Starts the current <see cref="DatabaseMaintenanceService2"/> instance.
        /// </summary>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
        /// <returns></returns>
        public override async Task StartAsync(CancellationToken cancellationToken)
        {
            var dbOserviceTrackings = await serviceTracker.GetDbOServiceTrackingListAsync();
            adapterEnvironment.ValidateAdapterEnvironment(dbOserviceTrackings, AdapterService.DatabaseMaintenanceService2, adapterConfiguration.DisableMachineNameValidation);

            // Cloud Analytics Publisher batch manifest: with the switch on, this service records its writer status before the tracking refresh below, which announces itself. It
            // writes no table that the publisher reads, so there is no unannounced write to check for.
            if (adapterConfiguration.EnableBatchManifest == true)
            {
                await gcapWriterStatusReporter.RecordServiceStartAsync(AdapterService.DatabaseMaintenanceService2, true);
            }

            await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async pollyContext =>
            {
                using (var adapterUOW = adapterContext.CreateUnitOfWork(Databases.AdapterDatabase))
                {
                    try
                    {
                        await serviceTracker.UpdateDbOServiceTrackingRecordAsync(adapterContext, AdapterService.DatabaseMaintenanceService2, adapterEnvironment.AdapterVersion.ToString(), adapterEnvironment.AdapterMachineName);
                        await adapterUOW.CommitAsync();
                    }
                    catch (Exception ex)
                    {
                        exceptionHelper.LogException(ex, NLogLogLevelName.Error, DefaultErrorMessagePrefix);
                        await adapterUOW.RollBackAsync();
                        throw;
                    }
                }
            }, new Context());

            // Load what the first iteration reads before base.StartAsync starts it: its partition run at startup reads the partition info, and when to partition
            // next depends on the latest maintenance logs. base.StartAsync runs ExecuteAsync as a task of its own and returns without waiting for it, so these
            // used to be loaded after it, while the first iteration could already be running, and a read slower than the iteration left the partition run to
            // read a partition info not yet loaded. Its NullReferenceException stopped the adapter.
            await GetCurrentDBPartitionInfoAsync();
            // Start-up: not ended by a stop, as before.
            await GetLatestDBMaintenanceLogsByTypeAsync(CancellationToken.None);

            // Only start this service if it has been configured to be enabled.
            logger.Info($"******** STARTING SERVICE: {CurrentClassName}");
            await base.StartAsync(cancellationToken);
        }

        /// <summary>
        /// Stops the current <see cref="DatabaseMaintenanceService2"/> instance.
        /// </summary>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
        /// <returns></returns>
        public override Task StopAsync(CancellationToken cancellationToken)
        {
            logger.Info($"******** STOPPED SERVICE: {CurrentClassName} ********");
            return base.StopAsync(cancellationToken);
        }

        /// <summary>
        /// Executes an UPDATE STATISTICS command on the SQL Server table identified in the <paramref name="dbvwStatForLevel1DBMaintenance_MSSQL"/>.
        /// </summary>
        /// <param name="dbvwStatForLevel1DBMaintenance_MSSQL">The <see cref="DbvwStatForLevel1DBMaintenance_MSSQL"/> from which the <see cref="DbvwStatForLevel1DBMaintenance_MSSQL.SchemaName"/> and <see cref="DbvwStatForLevel1DBMaintenance_MSSQL.TableName"/> will be used when generating the UPDATE STATISTICS statement.</param>
        /// <param name="methodCancellationTokenSource">The <see cref="CancellationTokenSource"/>.</param>
        /// <param name="stopToken">The service's stop token: it ends the statement's retries when the adapter stops. The database commands keep <paramref name="methodCancellationTokenSource"/>.</param>
        /// <returns></returns>
        public async Task UpdateStatisticsForMSSQLTableAsync(DbvwStatForLevel1DBMaintenance_MSSQL dbvwStatForLevel1DBMaintenance_MSSQL, CancellationTokenSource methodCancellationTokenSource, CancellationToken stopToken)
        {
            CancellationToken methodCancellationToken = methodCancellationTokenSource.Token;

            // Ensure that the provider type is SQLServer.
            if (adapterContext.ProviderType != ConnectionInfo.DataAccessProviderType.SQLServer)
            {
                throw new Exception($"The provider type '{adapterContext.ProviderType}' is not supported.");
            }

            // Validate identifiers for the schema and table names.
            if (!stringHelper.IsValidIdentifierForDatabaseObject(dbvwStatForLevel1DBMaintenance_MSSQL.SchemaName) || !stringHelper.IsValidIdentifierForDatabaseObject(dbvwStatForLevel1DBMaintenance_MSSQL.TableName))
            {
                throw new Exception($"The schema name '{dbvwStatForLevel1DBMaintenance_MSSQL.SchemaName}' and/or table name '{dbvwStatForLevel1DBMaintenance_MSSQL.TableName}' are not valid identifiers for a database object.");
            }

            // Build the SQL statement.
            var sql = $"UPDATE STATISTICS [{dbvwStatForLevel1DBMaintenance_MSSQL.SchemaName}].[{dbvwStatForLevel1DBMaintenance_MSSQL.TableName}];";

            // Execute the function.
            var startTimeUtc = DateTime.UtcNow;
            await asyncRetryPolicyForMaintenanceStatements.ExecuteAsync(async (pollyContext, _) =>
            {
                try
                {
                    await maintenanceStatementRepo.ExecuteAsync(sql, null, methodCancellationTokenSource, true, adapterContext);
                }
                catch (Exception ex) when (!AdapterStopTokens.IsStop(ex, stopToken, adapterStopTokens))
                {
                    exceptionHelper.LogException(ex, NLogLogLevelName.Error, DefaultErrorMessagePrefix);
                    throw;
                }
            }, new Context(), stopToken);
            var duration = DateTime.UtcNow - startTimeUtc;

            logger.Info($"Updated statistics on table {dbvwStatForLevel1DBMaintenance_MSSQL.SchemaName}.{dbvwStatForLevel1DBMaintenance_MSSQL.TableName} in {duration.TotalSeconds} seconds.");

            methodCancellationToken.ThrowIfCancellationRequested();
        }

        /// <summary>
        /// Executes a VACUUM command on the PostgreSQL table identified in the <paramref name="dbvwStatForLevel1DBMaintenance"/>.
        /// </summary>
        /// <param name="dbvwStatForLevel1DBMaintenance">The <see cref="DbvwStatForLevel1DBMaintenance_PG"/> from which the <see cref="DbvwStatForLevel1DBMaintenance_PG.SchemaName"/> and <see cref="DbvwStatForLevel1DBMaintenance_PG.TableName"/> will be used when generating the VACUUM SQL statement.</param>
        /// <param name="methodCancellationTokenSource">The <see cref="CancellationTokenSource"/>.</param>
        /// <param name="stopToken">The service's stop token: it ends the statement's retries when the adapter stops. The database commands keep <paramref name="methodCancellationTokenSource"/>.</param>
        /// <returns></returns>
        /// <exception cref="Exception"></exception>
        public async Task VacuumPostgresTableAsync(DbvwStatForLevel1DBMaintenance_PG dbvwStatForLevel1DBMaintenance, CancellationTokenSource methodCancellationTokenSource, CancellationToken stopToken)
        {
            CancellationToken methodCancellationToken = methodCancellationTokenSource.Token;

            // Ensure that the provider type is PostgreSQL.
            if (adapterContext.ProviderType != ConnectionInfo.DataAccessProviderType.PostgreSQL)
            {
                throw new Exception($"The provider type '{adapterContext.ProviderType}' is not supported.");
            }

            // Validate identifiers for the schema and table names.
            if (!stringHelper.IsValidIdentifierForDatabaseObject(dbvwStatForLevel1DBMaintenance.SchemaName) || !stringHelper.IsValidIdentifierForDatabaseObject(dbvwStatForLevel1DBMaintenance.TableName))
            {
                throw new Exception($"The schema name '{dbvwStatForLevel1DBMaintenance.SchemaName}' and/or table name '{dbvwStatForLevel1DBMaintenance.TableName}' are not valid identifiers for a database object.");
            }

            // Build the SQL statement.
            var sql = $"VACUUM \"{dbvwStatForLevel1DBMaintenance.SchemaName}\".\"{dbvwStatForLevel1DBMaintenance.TableName}\";";

            // Execute the function.
            var startTimeUtc = DateTime.UtcNow;
            await asyncRetryPolicyForMaintenanceStatements.ExecuteAsync(async (pollyContext, _) =>
            {
                try
                {
                    await maintenanceStatementRepo.ExecuteAsync(sql, null, methodCancellationTokenSource, true, adapterContext);
                }
                catch (Exception ex) when (!AdapterStopTokens.IsStop(ex, stopToken, adapterStopTokens))
                {
                    exceptionHelper.LogException(ex, NLogLogLevelName.Error, DefaultErrorMessagePrefix);
                    throw;
                }
            }, new Context(), stopToken);
            var duration = DateTime.UtcNow - startTimeUtc;

            logger.Info($"Vacuumed table {dbvwStatForLevel1DBMaintenance.SchemaName}.{dbvwStatForLevel1DBMaintenance.TableName} in {duration.TotalSeconds} seconds.");

            methodCancellationToken.ThrowIfCancellationRequested();
        }
    }
}
