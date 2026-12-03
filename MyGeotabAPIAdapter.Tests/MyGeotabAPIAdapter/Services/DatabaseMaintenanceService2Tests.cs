using Moq;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.EntityPersisters;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Helpers;
using MyGeotabAPIAdapter.Logging;
using MyGeotabAPIAdapter.Services;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Tests for <see cref="DatabaseMaintenanceService2"/>'s Cloud Analytics Publisher work. The manifest purge check does
    /// nothing with the batch manifest switched off, purges with the configured age when due, and never stops the service's
    /// iteration. The maintenance handshake: with the switch off, no run touches it; Level 2 is skipped when a present
    /// publisher doesn't acknowledge within the wait; the periodic partition run proceeds after its cap on the publisher,
    /// its request refreshed until the release; the partition run at startup proceeds after its bounded wait; and no
    /// handshake failure changes a run's outcome. The waits are shortened through the service's test seams. The database
    /// provider here is one no maintenance statement supports, so a run that proceeds fails at once and logs that it failed,
    /// which is how a test tells a run that proceeded from one that was skipped. Also that the service, started, loads the
    /// partition info before its first iteration reads it, and without exactly one partition info row fails to start
    /// without starting that iteration. And the partition run's calls, with their repositories swapped for mocks: on
    /// PostgreSQL, it calls the function - three arguments, one parameter object - until it reports that no partitions
    /// remain, through each run's own repository, fails as before when a call fails, stops calling at a stop or after its
    /// most calls per run; on SQL Server, it is one EXEC, as before.
    /// </summary>
    public class DatabaseMaintenanceService2Tests
    {
        const string Machine = "ADAPTER-HOST";
        const string Level2Failed = "Level 2 database maintenance failed";
        const string PartitionFailed = "database partition maintenance failed";

        static DatabaseMaintenanceService2 CreateService(bool enableBatchManifest, IGcapManifestPurger purger = null, int manifestMaxAgeDays = 30, IGcapMaintenanceRequestStore store = null, IExceptionHelper exceptionHelper = null,
            IStateMachine2<DbMyGeotabVersionInfo2> stateMachine = null, IAdapterStopTokens adapterStopTokens = null, DataAccessProviderType providerType = DataAccessProviderType.NullValue)
        {
            var configuration = new Mock<IAdapterConfiguration>();
            configuration.Setup(adapterConfiguration => adapterConfiguration.EnableBatchManifest).Returns(enableBatchManifest);
            configuration.Setup(adapterConfiguration => adapterConfiguration.ManifestMaxAgeDays).Returns(manifestMaxAgeDays);
            // Level 2 due at once, with no maintenance window.
            configuration.Setup(adapterConfiguration => adapterConfiguration.EnableLevel2DatabaseMaintenance).Returns(true);
            configuration.Setup(adapterConfiguration => adapterConfiguration.Level2DatabaseMaintenanceIntervalMinutes).Returns(1440);
            var environment = new Mock<IAdapterEnvironment<DbOServiceTracking2>>();
            environment.Setup(adapterEnvironment => adapterEnvironment.AdapterMachineName).Returns(Machine);
            var context = new Mock<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>();
            context.Setup(unitOfWorkContext => unitOfWorkContext.ProviderType).Returns(providerType);
            context.Setup(unitOfWorkContext => unitOfWorkContext.CreateUnitOfWork(It.IsAny<Databases>())).Returns(() => new UnitOfWork(new FakeDbConnection("adapter", []), 30));
            var service = new DatabaseMaintenanceService2(configuration.Object, environment.Object, Mock.Of<IAdapterDatabaseObjectNames>(),
                new NoWaitAwaiter<DatabaseMaintenanceService2>(), Mock.Of<IDateTimeHelper>(), exceptionHelper ?? Mock.Of<IExceptionHelper>(), Mock.Of<IGenericEntityPersister<DbDBMaintenanceLog2>>(),
                Mock.Of<IServiceTracker<DbOServiceTracking2>>(), stateMachine ?? new RecordingStateMachine(), Mock.Of<IStringHelper>(), context.Object, Mock.Of<IGcapWriterStatusReporter>(),
                purger ?? new Mock<IGcapManifestPurger>(MockBehavior.Strict).Object, store ?? new Mock<IGcapMaintenanceRequestStore>(MockBehavior.Strict).Object, adapterStopTokens ?? Mock.Of<IAdapterStopTokens>())
            {
                WaitTimeoutForPausingOtherServices = TimeSpan.FromMilliseconds(300),
                PublisherWaitCapForPartitionRun = TimeSpan.FromMilliseconds(400),
                PauseCheckInterval = TimeSpan.FromMilliseconds(10),
                PublisherRequestRefreshInterval = TimeSpan.FromMilliseconds(40)
            };
            typeof(DatabaseMaintenanceService2).GetProperty(nameof(DatabaseMaintenanceService2.CurrentDbDBPartitionInfo2))
                .SetValue(service, new DbDBPartitionInfo2 { InitialMinDateTimeUTC = new DateTime(2026, 1, 1), InitialPartitionInterval = "monthly" });
            return service;
        }

        /// <summary>
        /// Makes the next partition run the periodic one, as after a successful run at startup.
        /// </summary>
        static void MarkStartupPartitionRunDone(DatabaseMaintenanceService2 service)
        {
            typeof(DatabaseMaintenanceService2).GetField("initialPartitioningOnStartupCompleted", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(service, true);
        }

        static bool RunProceeded(Mock<IExceptionHelper> exceptionHelper, string failedRunMessage)
        {
            return exceptionHelper.Invocations.Any(invocation => invocation.Method.Name == nameof(IExceptionHelper.LogException) && invocation.Arguments[2] is string prefix && prefix.Contains(failedRunMessage));
        }

        /// <summary>
        /// The store's calls without the refreshes, which run on their own timer from the request on, so that under load one
        /// can come before the run's first read of the acknowledgement.
        /// </summary>
        static IEnumerable<string> WithoutRefreshes(IEnumerable<string> calls)
        {
            return calls.Where(call => call is not ("refresh" or "refreshed"));
        }

        [Fact]
        public async Task PurgeCheck_WithTheSwitchOff_DoesNothing()
        {
            var purger = new Mock<IGcapManifestPurger>(MockBehavior.Strict);
            var service = CreateService(false, purger.Object);

            await service.PurgeExpiredManifestRowsIfDueAsync(TestContext.Current.CancellationToken);

            purger.VerifyNoOtherCalls();
        }

        [Fact]
        public async Task PurgeCheck_WhenDue_PurgesWithTheConfiguredAge_AndNotAgainWithinTheInterval()
        {
            var purger = new Mock<IGcapManifestPurger>(MockBehavior.Strict);
            purger
                .Setup(manifestPurger => manifestPurger.PurgeExpiredAsync(45, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<GcapPurgeSummary> { new("Trips2", "TripProcessor2", 1, 3, 2, 10, DateTime.UtcNow, DateTime.UtcNow, null, null, null) });
            var service = CreateService(true, purger.Object, 45);

            await service.PurgeExpiredManifestRowsIfDueAsync(TestContext.Current.CancellationToken);
            await service.PurgeExpiredManifestRowsIfDueAsync(TestContext.Current.CancellationToken);

            purger.Verify(manifestPurger => manifestPurger.PurgeExpiredAsync(45, It.IsAny<CancellationToken>()), Times.Once);
            purger.VerifyNoOtherCalls();
        }

        [Fact]
        public async Task PurgeCheck_WhenThePurgeFails_DoesNotThrow_AndWaitsAFullIntervalForTheNextCheck()
        {
            var purger = new Mock<IGcapManifestPurger>(MockBehavior.Strict);
            purger
                .Setup(manifestPurger => manifestPurger.PurgeExpiredAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("The database is unavailable."));
            var service = CreateService(true, purger.Object);

            await service.PurgeExpiredManifestRowsIfDueAsync(TestContext.Current.CancellationToken);
            await service.PurgeExpiredManifestRowsIfDueAsync(TestContext.Current.CancellationToken);

            purger.Verify(manifestPurger => manifestPurger.PurgeExpiredAsync(30, It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public async Task PurgeCheck_WhenCancelled_Rethrows()
        {
            var purger = new Mock<IGcapManifestPurger>(MockBehavior.Strict);
            purger
                .Setup(manifestPurger => manifestPurger.PurgeExpiredAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new OperationCanceledException());
            var service = CreateService(true, purger.Object);

            await Assert.ThrowsAsync<OperationCanceledException>(() => service.PurgeExpiredManifestRowsIfDueAsync(TestContext.Current.CancellationToken));
        }

        [Fact(Timeout = 30000)]
        public async Task WithTheSwitchOff_NoRunTouchesTheHandshake()
        {
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            // A recording store, not a strict mock: the handshake swallows its store's failures, so a strict mock's refusal
            // would go unseen.
            var store = new FakeMaintenanceRequestStore { IsPresent = true };

            // Each run proceeds.
            var level2ExceptionHelper = new Mock<IExceptionHelper>();
            await CreateService(false, store: store, exceptionHelper: level2ExceptionHelper.Object).ExecuteLevel2DatabaseMaintenanceIfNeededAsync(cancellationTokenSource, TestContext.Current.CancellationToken);
            Assert.True(RunProceeded(level2ExceptionHelper, Level2Failed));

            var partitionExceptionHelper = new Mock<IExceptionHelper>();
            var periodicService = CreateService(false, store: store, exceptionHelper: partitionExceptionHelper.Object);
            MarkStartupPartitionRunDone(periodicService);
            await periodicService.PartitionDatabaseIfNeededAsync(cancellationTokenSource, TestContext.Current.CancellationToken);
            Assert.True(RunProceeded(partitionExceptionHelper, PartitionFailed));

            var startupFailure = await Assert.ThrowsAsync<Exception>(() => CreateService(false, store: store).PartitionDatabaseIfNeededAsync(cancellationTokenSource, TestContext.Current.CancellationToken));
            Assert.Contains("not supported", startupFailure.Message);

            Assert.Empty(store.CallsSnapshot());
        }

        [Fact(Timeout = 30000)]
        public async Task Level2_WhenAPresentPublisherDoesNotAcknowledge_IsSkippedAfterTheWait_AndItsRequestReleased()
        {
            var exceptionHelper = new Mock<IExceptionHelper>();
            var store = new FakeMaintenanceRequestStore { IsPresent = true };
            var service = CreateService(true, store: store, exceptionHelper: exceptionHelper.Object);
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var stopwatch = Stopwatch.StartNew();

            var maintenanceLog = await service.ExecuteLevel2DatabaseMaintenanceIfNeededAsync(cancellationTokenSource, TestContext.Current.CancellationToken);

            Assert.True(stopwatch.Elapsed >= service.WaitTimeoutForPausingOtherServices);
            Assert.False(maintenanceLog.Success);
            Assert.False(RunProceeded(exceptionHelper, Level2Failed));
            var calls = store.CallsSnapshot();
            Assert.Equal(new[] { "read", $"request Level2 {Machine}", "read-ack" }, WithoutRefreshes(calls).Take(3));
            Assert.Equal("release", calls[^1]);
        }

        [Fact(Timeout = 30000)]
        public async Task Level2_WhenThePublisherAcknowledges_Proceeds_AndReleasesTheRequestAfterTheRun()
        {
            var exceptionHelper = new Mock<IExceptionHelper>();
            var store = new FakeMaintenanceRequestStore { IsPresent = true, AcknowledgedFromRead = 2 };
            var service = CreateService(true, store: store, exceptionHelper: exceptionHelper.Object);
            service.WaitTimeoutForPausingOtherServices = TimeSpan.FromSeconds(10);
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

            await service.ExecuteLevel2DatabaseMaintenanceIfNeededAsync(cancellationTokenSource, TestContext.Current.CancellationToken);

            Assert.True(RunProceeded(exceptionHelper, Level2Failed));
            var calls = store.CallsSnapshot();
            Assert.Equal(new[] { "read", $"request Level2 {Machine}", "read-ack", "read-ack" }, calls.Where(call => call is not ("refresh" or "refreshed" or "release")));
            Assert.Equal("release", calls[^1]);
        }

        [Fact(Timeout = 30000)]
        public async Task PeriodicPartitionRun_WhenAPresentPublisherDoesNotAcknowledge_ProceedsAfterItsCap_WithItsRequestRefreshedUntilTheRelease()
        {
            var exceptionHelper = new Mock<IExceptionHelper>();
            // The acknowledgement reads wait for two refreshes, so the count asserted below doesn't depend on how often a
            // busy machine runs the refresh loop within the 400 ms cap.
            var store = new FakeMaintenanceRequestStore { IsPresent = true, AcknowledgementReadsWaitForRefreshes = 2 };
            var service = CreateService(true, store: store, exceptionHelper: exceptionHelper.Object);
            MarkStartupPartitionRunDone(service);
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var stopwatch = Stopwatch.StartNew();

            var maintenanceLog = await service.PartitionDatabaseIfNeededAsync(cancellationTokenSource, TestContext.Current.CancellationToken);

            Assert.True(stopwatch.Elapsed >= service.PublisherWaitCapForPartitionRun);
            Assert.False(maintenanceLog.Success);
            Assert.True(RunProceeded(exceptionHelper, PartitionFailed));
            var calls = store.CallsSnapshot();
            Assert.Equal(new[] { "read", $"request Partition {Machine}", "read-ack" }, WithoutRefreshes(calls).Take(3));
            Assert.True(calls.Count(call => call == "refreshed") >= 2);
            Assert.Equal("release", calls[^1]);
        }

        [Fact(Timeout = 30000)]
        public async Task StartupPartitionRun_WhenAPresentPublisherDoesNotAcknowledge_ProceedsAfterTheWait()
        {
            var store = new FakeMaintenanceRequestStore { IsPresent = true };
            var service = CreateService(true, store: store);
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var stopwatch = Stopwatch.StartNew();

            // A failure at startup propagates, as always.
            var startupFailure = await Assert.ThrowsAsync<Exception>(() => service.PartitionDatabaseIfNeededAsync(cancellationTokenSource, TestContext.Current.CancellationToken));

            Assert.Contains("not supported", startupFailure.Message);
            Assert.True(stopwatch.Elapsed >= service.WaitTimeoutForPausingOtherServices);
            var calls = store.CallsSnapshot();
            Assert.Equal(new[] { "read", $"request StartupPartition {Machine}", "read-ack" }, WithoutRefreshes(calls).Take(3));
            Assert.Equal("release", calls[^1]);
        }

        [Fact(Timeout = 30000)]
        public async Task HandshakeFailures_LeaveEachRunsOutcomeAsWithTheSwitchOff()
        {
            static FakeMaintenanceRequestStore FailingStore() => new()
            {
                IsPresent = true,
                ReadFailure = new InvalidOperationException("The read failed."),
                WriteFailure = new InvalidOperationException("The write failed.")
            };
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

            // Level 2 proceeds.
            var level2ExceptionHelper = new Mock<IExceptionHelper>();
            await CreateService(true, store: FailingStore(), exceptionHelper: level2ExceptionHelper.Object).ExecuteLevel2DatabaseMaintenanceIfNeededAsync(cancellationTokenSource, TestContext.Current.CancellationToken);
            Assert.True(RunProceeded(level2ExceptionHelper, Level2Failed));

            // The periodic partition run proceeds without waiting for its cap.
            var partitionExceptionHelper = new Mock<IExceptionHelper>();
            var periodicService = CreateService(true, store: FailingStore(), exceptionHelper: partitionExceptionHelper.Object);
            periodicService.PublisherWaitCapForPartitionRun = TimeSpan.FromMinutes(10);
            MarkStartupPartitionRunDone(periodicService);
            await periodicService.PartitionDatabaseIfNeededAsync(cancellationTokenSource, TestContext.Current.CancellationToken);
            Assert.True(RunProceeded(partitionExceptionHelper, PartitionFailed));

            // The partition run at startup proceeds without waiting.
            var startupService = CreateService(true, store: FailingStore());
            startupService.WaitTimeoutForPausingOtherServices = TimeSpan.FromMinutes(5);
            var startupFailure = await Assert.ThrowsAsync<Exception>(() => startupService.PartitionDatabaseIfNeededAsync(cancellationTokenSource, TestContext.Current.CancellationToken));
            Assert.Contains("not supported", startupFailure.Message);
        }

        [Fact(Timeout = 30000)]
        public async Task FailedRefreshesAndAFailedRelease_LeaveTheRunsOutcomeUnchanged()
        {
            var exceptionHelper = new Mock<IExceptionHelper>();
            var store = new FakeMaintenanceRequestStore
            {
                IsPresent = true,
                AcknowledgedFromRead = 3,
                RefreshFailure = new InvalidOperationException("The refresh failed."),
                ReleaseFailure = new InvalidOperationException("The release failed.")
            };
            var service = CreateService(true, store: store, exceptionHelper: exceptionHelper.Object);
            service.WaitTimeoutForPausingOtherServices = TimeSpan.FromSeconds(10);
            service.PauseCheckInterval = TimeSpan.FromMilliseconds(60);
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

            var maintenanceLog = await service.ExecuteLevel2DatabaseMaintenanceIfNeededAsync(cancellationTokenSource, TestContext.Current.CancellationToken);

            Assert.False(maintenanceLog.Success);
            Assert.True(RunProceeded(exceptionHelper, Level2Failed));
            var calls = store.CallsSnapshot();
            Assert.Contains("refreshed", calls);
            Assert.Equal("release", calls[^1]);
        }

        // A failure that the transaction retry policies retry, as they do every failure to open a connection during a database
        // outage. The first wait between attempts is at least 2 seconds.
        const string OpenConnectionFailureMessage = "An exception occurred while attempting to get an open database connection.";

        // How long a stop may take to end a retry or a wait. It ends the wait at once; the margin is for a busy machine.
        static readonly TimeSpan PromptStopLimit = TimeSpan.FromSeconds(2);

        /// <summary>
        /// A repository whose reads and statements fail as during a database outage while <paramref name="outage"/> says so,
        /// completing <paramref name="firstFailure"/>, and succeed after.
        /// </summary>
        static Mock<IBaseRepository<DbDBMaintenanceLog2>> CreateOutageRepository(Func<bool> outage, TaskCompletionSource firstFailure)
        {
            var repository = new Mock<IBaseRepository<DbDBMaintenanceLog2>>();
            repository
                .Setup(repo => repo.GetAllAsync(It.IsAny<CancellationTokenSource>(), It.IsAny<int?>(), It.IsAny<DateTime?>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<IDatabaseUnitOfWorkContext>()))
                .Returns(() =>
                {
                    if (outage())
                    {
                        firstFailure.TrySetResult();
                        return Task.FromException<IEnumerable<DbDBMaintenanceLog2>>(new Exception(OpenConnectionFailureMessage));
                    }
                    return Task.FromResult<IEnumerable<DbDBMaintenanceLog2>>(new List<DbDBMaintenanceLog2>());
                });
            repository
                .Setup(repo => repo.ExecuteAsync(It.IsAny<string>(), It.IsAny<object[]>(), It.IsAny<CancellationTokenSource>(), It.IsAny<bool>(), It.IsAny<IDatabaseUnitOfWorkContext>()))
                .Returns(() =>
                {
                    if (outage())
                    {
                        firstFailure.TrySetResult();
                        return Task.FromException<bool>(new Exception(OpenConnectionFailureMessage));
                    }
                    return Task.FromResult(true);
                });
            return repository;
        }

        /// <summary>
        /// A PostgreSQL partition function repository whose calls fail as during a database outage while
        /// <paramref name="outage"/> says so, completing <paramref name="firstFailure"/>, and report that no partitions remain
        /// after.
        /// </summary>
        static Mock<IBaseRepository<DbPartitionFunctionResult>> CreateOutagePartitionFunctionRepository(Func<bool> outage, TaskCompletionSource firstFailure)
        {
            return CreatePartitionFunctionRepository(_ =>
            {
                if (outage())
                {
                    firstFailure.TrySetResult();
                    return Task.FromException<IEnumerable<DbPartitionFunctionResult>>(new Exception(OpenConnectionFailureMessage));
                }
                return FunctionResultAsync(false);
            });
        }

        // The PostgreSQL partition function's call, as the service must make it: three arguments, so that it binds to the
        // batching function even where an old two-argument function remains beside it.
        const string PartitionFunctionSql = @"SELECT public.""spManagePartitions""(@MinDateTimeUTC::timestamp without time zone, @PartitionInterval::text, @MaxPartitionsToCreate::integer) AS ""MorePartitionsRemain"";";

        // The repository fields of the service that the partition run uses on PostgreSQL: at startup, and in the periodic run.
        const string StartupPartitionFunctionRepoField = "partitionFunctionRepo";
        const string PeriodicPartitionFunctionRepoField = "partitionFunctionMaintenanceStatementRepo";

        /// <summary>
        /// One call's result of the PostgreSQL partition function.
        /// </summary>
        static Task<IEnumerable<DbPartitionFunctionResult>> FunctionResultAsync(bool morePartitionsRemain)
        {
            return Task.FromResult<IEnumerable<DbPartitionFunctionResult>>(new[] { new DbPartitionFunctionResult { MorePartitionsRemain = morePartitionsRemain } });
        }

        /// <summary>
        /// A PostgreSQL partition function repository whose n-th call (from 1) returns what <paramref name="call"/> returns
        /// for n. Strict: anything but a query fails.
        /// </summary>
        static Mock<IBaseRepository<DbPartitionFunctionResult>> CreatePartitionFunctionRepository(Func<int, Task<IEnumerable<DbPartitionFunctionResult>>> call)
        {
            var repository = new Mock<IBaseRepository<DbPartitionFunctionResult>>(MockBehavior.Strict);
            var calls = 0;
            repository
                .Setup(repo => repo.QueryAsync(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<CancellationTokenSource>(), It.IsAny<bool>(), It.IsAny<IDatabaseUnitOfWorkContext>()))
                .Returns(() => call(Interlocked.Increment(ref calls)));
            return repository;
        }

        static int QueryCount(Mock<IBaseRepository<DbPartitionFunctionResult>> repository)
        {
            return repository.Invocations.Count(invocation => invocation.Method.Name == nameof(IBaseRepository<DbPartitionFunctionResult>.QueryAsync));
        }

        static void SetRepository(DatabaseMaintenanceService2 service, string fieldName, object repository)
        {
            typeof(DatabaseMaintenanceService2).GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(service, repository);
        }

        /// <summary>
        /// A service on PostgreSQL whose partition run at startup, and whose periodic run, call the given repositories.
        /// </summary>
        static DatabaseMaintenanceService2 CreatePostgreSqlPartitionService(Mock<IBaseRepository<DbPartitionFunctionResult>> startupRepository, Mock<IBaseRepository<DbPartitionFunctionResult>> periodicRepository = null, IExceptionHelper exceptionHelper = null)
        {
            var service = CreateService(false, exceptionHelper: exceptionHelper, providerType: DataAccessProviderType.PostgreSQL);
            SetRepository(service, StartupPartitionFunctionRepoField, startupRepository.Object);
            SetRepository(service, PeriodicPartitionFunctionRepoField, (periodicRepository ?? new Mock<IBaseRepository<DbPartitionFunctionResult>>(MockBehavior.Strict)).Object);
            return service;
        }

        /// <summary>
        /// On PostgreSQL, the partition run calls the function until it reports that no partitions remain - one batch per
        /// call - and the run succeeds.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task PostgreSqlStartupPartitionRun_CallsTheFunctionUntilItReportsNoneRemain()
        {
            var repository = CreatePartitionFunctionRepository(call => FunctionResultAsync(call < 3));
            var service = CreatePostgreSqlPartitionService(repository);
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

            var maintenanceLog = await service.PartitionDatabaseIfNeededAsync(cancellationTokenSource, TestContext.Current.CancellationToken);

            Assert.Equal(3, QueryCount(repository));
            Assert.True(maintenanceLog.Success);
            Assert.Equal((short)DBMaintenanceType.Partition.Id, maintenanceLog.MaintenanceTypeId);
        }

        [Fact(Timeout = 30000)]
        public async Task PostgreSqlStartupPartitionRun_WhenTheFirstCallReportsNoneRemain_CallsOnce()
        {
            var repository = CreatePartitionFunctionRepository(_ => FunctionResultAsync(false));
            var service = CreatePostgreSqlPartitionService(repository);
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

            var maintenanceLog = await service.PartitionDatabaseIfNeededAsync(cancellationTokenSource, TestContext.Current.CancellationToken);

            Assert.Equal(1, QueryCount(repository));
            Assert.True(maintenanceLog.Success);
        }

        /// <summary>
        /// Every call gives the function three arguments, the cap included, through ONE parameter object on a standalone
        /// connection. Dapper runs an execute once for each element of a sequence of parameter objects, but a query
        /// refuses one: given the array the SQL Server statement takes, every call would fail on a real database.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task PostgreSqlPartitionRun_EveryCall_IsTheThreeArgumentCall_WithOneParameterObjectCarryingTheCap()
        {
            var repository = CreatePartitionFunctionRepository(call => FunctionResultAsync(call < 2));
            var service = CreatePostgreSqlPartitionService(repository);
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

            await service.PartitionDatabaseIfNeededAsync(cancellationTokenSource, TestContext.Current.CancellationToken);

            var calls = repository.Invocations.Where(invocation => invocation.Method.Name == nameof(IBaseRepository<DbPartitionFunctionResult>.QueryAsync)).ToList();
            Assert.Equal(2, calls.Count);
            foreach (var call in calls)
            {
                Assert.Equal(PartitionFunctionSql, call.Arguments[0]);
                var parameters = call.Arguments[1];
                Assert.NotNull(parameters);
                Assert.False(parameters is System.Collections.IEnumerable, $"The parameters are a {parameters.GetType().Name}, a sequence, which a query refuses.");
                object Parameter(string name) => parameters.GetType().GetProperty(name)?.GetValue(parameters);
                Assert.Equal(180, Parameter("MaxPartitionsToCreate"));
                Assert.Equal(new DateTime(2026, 1, 1), Parameter("MinDateTimeUTC"));
                Assert.Equal("monthly", Parameter("PartitionInterval"));
                Assert.Equal(3, parameters.GetType().GetProperties().Length);
                Assert.True((bool)call.Arguments[3], "The call did not use a standalone connection, and so a transaction of its own.");
            }
        }

        /// <summary>
        /// The run at startup calls the function through the repository with the ordinary timeouts, and the periodic run
        /// through the one whose single attempt has the longest timeout, as the periodic run's statement did before.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task PostgreSqlPartitionRun_AtStartupAndPeriodically_UsesEachRunsRepository()
        {
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

            var startupRepository = CreatePartitionFunctionRepository(_ => FunctionResultAsync(false));
            var periodicRepository = CreatePartitionFunctionRepository(_ => FunctionResultAsync(false));
            var startupService = CreatePostgreSqlPartitionService(startupRepository, periodicRepository);
            Assert.True((await startupService.PartitionDatabaseIfNeededAsync(cancellationTokenSource, TestContext.Current.CancellationToken)).Success);
            Assert.Equal(1, QueryCount(startupRepository));
            Assert.Equal(0, QueryCount(periodicRepository));

            startupRepository = CreatePartitionFunctionRepository(_ => FunctionResultAsync(false));
            periodicRepository = CreatePartitionFunctionRepository(_ => FunctionResultAsync(false));
            var periodicService = CreatePostgreSqlPartitionService(startupRepository, periodicRepository);
            MarkStartupPartitionRunDone(periodicService);
            Assert.True((await periodicService.PartitionDatabaseIfNeededAsync(cancellationTokenSource, TestContext.Current.CancellationToken)).Success);
            Assert.Equal(0, QueryCount(startupRepository));
            Assert.Equal(1, QueryCount(periodicRepository));
        }

        /// <summary>
        /// A periodic run whose second call fails is recorded as failed, as a failed run always was, after its first call
        /// succeeded; it makes no further call. The failure is one the bounded policy doesn't retry.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task PostgreSqlPeriodicPartitionRun_WhenTheSecondCallFails_IsRecordedAsFailed()
        {
            var exceptionHelper = new Mock<IExceptionHelper>();
            var periodicRepository = CreatePartitionFunctionRepository(call => call == 1
                ? FunctionResultAsync(true)
                : Task.FromException<IEnumerable<DbPartitionFunctionResult>>(new InvalidOperationException("The partition function failed.")));
            var service = CreatePostgreSqlPartitionService(new Mock<IBaseRepository<DbPartitionFunctionResult>>(MockBehavior.Strict), periodicRepository, exceptionHelper.Object);
            MarkStartupPartitionRunDone(service);
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

            var maintenanceLog = await service.PartitionDatabaseIfNeededAsync(cancellationTokenSource, TestContext.Current.CancellationToken);

            Assert.False(maintenanceLog.Success);
            Assert.Equal(2, QueryCount(periodicRepository));
            Assert.True(RunProceeded(exceptionHelper, PartitionFailed));
        }

        /// <summary>
        /// A run at startup whose second call fails fails, as a failed run at startup always did, after its first call
        /// succeeded. The failure is one the policy doesn't retry.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task PostgreSqlStartupPartitionRun_WhenTheSecondCallFails_Propagates()
        {
            var repository = CreatePartitionFunctionRepository(call => call == 1
                ? FunctionResultAsync(true)
                : Task.FromException<IEnumerable<DbPartitionFunctionResult>>(new InvalidOperationException("The partition function failed.")));
            var service = CreatePostgreSqlPartitionService(repository);
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => service.PartitionDatabaseIfNeededAsync(cancellationTokenSource, TestContext.Current.CancellationToken));

            Assert.Equal("The partition function failed.", failure.Message);
            Assert.Equal(2, QueryCount(repository));
        }

        /// <summary>
        /// A function that keeps reporting that partitions remain - which a working one cannot, since each call creates at
        /// least one period's partitions - fails the run after <see cref="DatabaseMaintenanceService2.MaxPartitionFunctionCallsPerRun"/>
        /// calls, rather than keep it calling forever.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task PostgreSqlPartitionRun_WhenTheFunctionKeepsReportingMoreRemain_FailsAfterTheMostCallsPerRun()
        {
            var repository = CreatePartitionFunctionRepository(_ => FunctionResultAsync(true));
            var service = CreatePostgreSqlPartitionService(repository);
            service.MaxPartitionFunctionCallsPerRun = 3;
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

            var failure = await Assert.ThrowsAsync<Exception>(() => service.PartitionDatabaseIfNeededAsync(cancellationTokenSource, TestContext.Current.CancellationToken));

            Assert.Contains("after 3 calls", failure.Message);
            Assert.Equal(3, QueryCount(repository));
        }

        /// <summary>
        /// A stop requested while the first call runs lets that call finish - its batch is committed - and ends the run with
        /// an OperationCanceledException before a second call.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task PostgreSqlPartitionRun_WhenStoppedDuringTheFirstCall_EndsWithOperationCanceledException_WithoutASecondCall()
        {
            var firstCallStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstCallResult = new TaskCompletionSource<IEnumerable<DbPartitionFunctionResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var repository = CreatePartitionFunctionRepository(call =>
            {
                if (call == 1)
                {
                    firstCallStarted.TrySetResult();
#pragma warning disable VSTHRD003 // Avoid awaiting foreign Tasks: the first call's result, which the test completes after its stop.
                    return firstCallResult.Task;
#pragma warning restore VSTHRD003 // Avoid awaiting foreign Tasks
                }
                return FunctionResultAsync(false);
            });
            var service = CreatePostgreSqlPartitionService(repository);
            using var commandTokenSource = new CancellationTokenSource();
            using var stop = new CancellationTokenSource();

            var run = service.PartitionDatabaseIfNeededAsync(commandTokenSource, stop.Token);
            await firstCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

            await stop.CancelAsync();
            firstCallResult.SetResult(new[] { new DbPartitionFunctionResult { MorePartitionsRemain = true } });

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(PromptStopLimit, TestContext.Current.CancellationToken));
            Assert.Equal(1, QueryCount(repository));
        }

        /// <summary>
        /// On SQL Server, the partition run is one EXEC of the procedure, through the statement repository, as before: the
        /// PostgreSQL function's repositories are not used.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task SqlServerPartitionRun_IsOneExecOfTheProcedure()
        {
            var service = CreateService(false, providerType: DataAccessProviderType.SQLServer);
            var statementRepository = new Mock<IBaseRepository<DbDBMaintenanceLog2>>(MockBehavior.Strict);
            statementRepository
                .Setup(repo => repo.ExecuteAsync(It.IsAny<string>(), It.IsAny<object[]>(), It.IsAny<CancellationTokenSource>(), It.IsAny<bool>(), It.IsAny<IDatabaseUnitOfWorkContext>()))
                .ReturnsAsync(true);
            SetRepository(service, "dbDBMaintenanceLog2Repo", statementRepository.Object);
            var startupFunctionRepository = new Mock<IBaseRepository<DbPartitionFunctionResult>>(MockBehavior.Strict);
            var periodicFunctionRepository = new Mock<IBaseRepository<DbPartitionFunctionResult>>(MockBehavior.Strict);
            SetRepository(service, StartupPartitionFunctionRepoField, startupFunctionRepository.Object);
            SetRepository(service, PeriodicPartitionFunctionRepoField, periodicFunctionRepository.Object);
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

            var maintenanceLog = await service.PartitionDatabaseIfNeededAsync(cancellationTokenSource, TestContext.Current.CancellationToken);

            Assert.True(maintenanceLog.Success);
            var execute = Assert.Single(statementRepository.Invocations);
            Assert.Equal(nameof(IBaseRepository<DbDBMaintenanceLog2>.ExecuteAsync), execute.Method.Name);
            Assert.StartsWith("EXEC [dbo].[spManagePartitions]", (string)execute.Arguments[0]);
            Assert.Single((object[])execute.Arguments[1]);
            Assert.Empty(startupFunctionRepository.Invocations);
            Assert.Empty(periodicFunctionRepository.Invocations);
        }

        /// <summary>
        /// The iteration's read of the latest maintenance logs, which follows any maintenance run, retrying through a database
        /// outage: the adapter's stop signal must end it and the service at once, cancelled, with nothing logged as fatal and
        /// nothing handed to the state machine. The read wrapped every failure, the stop's cancellation included, in an
        /// exception that the service treats as fatal, and a fatal error ends the process.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_WhenTheAdapterStopsWhileTheMaintenanceLogReadRetries_EndsCanceled_WithNoFatalError()
        {
            using var adapterStopTokens = new SwappableAdapterStopTokens();
            using var stopping = new CancellationTokenSource();
            var outage = true;
            var firstFailure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var exceptionHelper = new Mock<IExceptionHelper>();
            var stateMachine = new RecordingStateMachine();
            // Level 2 is due, and fails at once on this provider, so the iteration has a maintenance log to write and then reads them.
            var service = CreateService(false, exceptionHelper: exceptionHelper.Object, stateMachine: stateMachine, adapterStopTokens: adapterStopTokens);
            MarkStartupPartitionRunDone(service);
            typeof(DatabaseMaintenanceService2).GetField("dbDBMaintenanceLog2Repo", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(service, CreateOutageRepository(() => Volatile.Read(ref outage), firstFailure).Object);

            var run = (Task)typeof(DatabaseMaintenanceService2).GetMethod("ExecuteAsync", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(service, new object[] { stopping.Token });
            try
            {
                await firstFailure.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
                await Task.Delay(TimeSpan.FromMilliseconds(250), TestContext.Current.CancellationToken);

                adapterStopTokens.SignalStop();
                await Task.WhenAny(run, Task.Delay(PromptStopLimit, TestContext.Current.CancellationToken));

                Assert.True(run.IsCompleted, $"The service was still running {PromptStopLimit.TotalSeconds:0} seconds after the adapter's stop signal: its read kept retrying.");
                Assert.True(run.IsCanceled, $"The service ended {run.Status}, not Canceled: {run.Exception?.GetBaseException().Message}");
                Assert.DoesNotContain(exceptionHelper.Invocations, invocation => invocation.Method.Name == nameof(IExceptionHelper.LogException) && invocation.Arguments[1] is NLogLogLevelName.Fatal);
                Assert.Empty(stateMachine.HandledExceptions);
            }
            finally
            {
                Volatile.Write(ref outage, false);
                await stopping.CancelAsync();
                await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            }
        }

        /// <summary>
        /// The partition run retrying through a database outage: the stop token it is given must end the retry at once.
        /// Before, it had none, and the run at startup retried for as long as the outage lasted.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task PartitionRun_WhenStoppedWhileItsStatementRetries_EndsWithOperationCanceledException()
        {
            var outage = true;
            var firstFailure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var service = CreateService(false, providerType: DataAccessProviderType.PostgreSQL);
            SetRepository(service, StartupPartitionFunctionRepoField, CreateOutagePartitionFunctionRepository(() => Volatile.Read(ref outage), firstFailure).Object);
            using var commandTokenSource = new CancellationTokenSource();
            using var stop = new CancellationTokenSource();

            var run = service.PartitionDatabaseIfNeededAsync(commandTokenSource, stop.Token);
            try
            {
                await firstFailure.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
                await Task.Delay(TimeSpan.FromMilliseconds(250), TestContext.Current.CancellationToken);

                await stop.CancelAsync();

                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(PromptStopLimit, TestContext.Current.CancellationToken));
            }
            finally
            {
                Volatile.Write(ref outage, false);
                await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            }
        }

        /// <summary>
        /// The partition run at startup waiting for a present Cloud Analytics Publisher that doesn't acknowledge: the stop
        /// token must end the wait at once. Before, the wait was given only the iteration's own token, which no stop cancels,
        /// and ran on to its timeout.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task StartupPartitionRun_WaitForThePublisher_EndsAtAStop()
        {
            var store = new FakeMaintenanceRequestStore { IsPresent = true };
            var service = CreateService(true, store: store);
            service.WaitTimeoutForPausingOtherServices = TimeSpan.FromMinutes(1);
            using var stop = new CancellationTokenSource();
            var publisherPause = await service.BeginPublisherPauseIfEnabledAsync(GcapMaintenanceOperation.StartupPartition, TestContext.Current.CancellationToken);
            try
            {
                Assert.True(publisherPause.IsWaitingForPublisher);
                var wait = service.WaitForPublisherBeforeStartupPartitionRunAsync(publisherPause, TestContext.Current.CancellationToken, stop.Token);
                await Task.Delay(TimeSpan.FromMilliseconds(200), TestContext.Current.CancellationToken);
                Assert.False(wait.IsCompleted, "The wait for the publisher ended before the stop.");

                await stop.CancelAsync();

                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.WaitAsync(PromptStopLimit, TestContext.Current.CancellationToken));
            }
            finally
            {
                await publisherPause.ReleaseAsync();
            }
        }

        /// <summary>
        /// The pause of the other services for the periodic partition run, with a service that never pauses: the stop token
        /// must end the wait at once, well within the run's limit on it. Before, the wait was given only the iteration's own
        /// token, which no stop cancels.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task PauseOtherServices_ForThePeriodicPartitionRun_EndsAtAStop()
        {
            var stateMachine = new RecordingStateMachine { ServicesNotYetPausedForDbMaintenance = nameof(DeviceProcessor2) };
            var service = CreateService(false, stateMachine: stateMachine);
            service.ServicesWaitLimitForPartitionRun = TimeSpan.FromMinutes(1);
            using var commandTokenSource = new CancellationTokenSource();
            using var stop = new CancellationTokenSource();

            var wait = service.PauseOtherServicesForDatabaseMaintenanceAsync(commandTokenSource, stop.Token, true);
            await Task.Delay(TimeSpan.FromMilliseconds(200), TestContext.Current.CancellationToken);
            Assert.False(wait.IsCompleted, "The wait for the other services ended before the stop.");

            await stop.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.WaitAsync(PromptStopLimit, TestContext.Current.CancellationToken));
        }

        /// <summary>
        /// The periodic partition run's wait for the other services is limited: with a service that never pauses, the wait
        /// ends after <see cref="DatabaseMaintenanceService2.ServicesWaitLimitForPartitionRun"/> - not the shorter Level 2
        /// wait - returns false, and releases the pause it requested. It used to wait without limit.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task PauseOtherServices_ForThePeriodicPartitionRun_StopsWaitingAfterItsLimit_AndReleasesThePause()
        {
            var stateMachine = new RecordingStateMachine { ServicesNotYetPausedForDbMaintenance = nameof(DeviceProcessor2) };
            var service = CreateService(false, stateMachine: stateMachine);
            service.ServicesWaitLimitForPartitionRun = TimeSpan.FromMilliseconds(800);
            using var commandTokenSource = new CancellationTokenSource();
            var stopwatch = Stopwatch.StartNew();

            var paused = await service.PauseOtherServicesForDatabaseMaintenanceAsync(commandTokenSource, TestContext.Current.CancellationToken, true);

            Assert.False(paused);
            Assert.True(stopwatch.Elapsed >= service.ServicesWaitLimitForPartitionRun, $"The wait ended after {stopwatch.Elapsed}, before its limit.");
            Assert.Equal(new[] { (StateReason.AdapterDatabaseMaintenance, true), (StateReason.AdapterDatabaseMaintenance, false) }, stateMachine.StateReasonChanges);
        }

        /// <summary>
        /// Level 2's wait for the other services keeps its own, shorter limit, whatever the partition run's.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task PauseOtherServices_ForLevel2_KeepsItsOwnWait()
        {
            var stateMachine = new RecordingStateMachine { ServicesNotYetPausedForDbMaintenance = nameof(DeviceProcessor2) };
            var service = CreateService(false, stateMachine: stateMachine);
            service.ServicesWaitLimitForPartitionRun = TimeSpan.FromMinutes(1);
            using var commandTokenSource = new CancellationTokenSource();

            var paused = await service.PauseOtherServicesForDatabaseMaintenanceAsync(commandTokenSource, TestContext.Current.CancellationToken, false).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

            Assert.False(paused);
            Assert.Equal((StateReason.AdapterDatabaseMaintenance, false), stateMachine.StateReasonChanges[^1]);
        }

        /// <summary>
        /// A periodic partition run whose other services don't pause within its limit is recorded as a failed run, without
        /// calling the partition function, so that it is attempted again after the failed-run delay - not on the next tick,
        /// and not never - and the publisher's request is released. It used to wait without limit.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task PeriodicPartitionRun_WhenAServiceDoesNotPauseWithinItsLimit_IsRecordedAsFailed_WithoutRunning()
        {
            var exceptionHelper = new Mock<IExceptionHelper>();
            var stateMachine = new RecordingStateMachine { ServicesNotYetPausedForDbMaintenance = nameof(DeviceProcessor2) };
            // The publisher acknowledges at once, so that only the services hold the run.
            var store = new FakeMaintenanceRequestStore { IsPresent = true, AcknowledgedFromRead = 1 };
            var service = CreateService(true, store: store, exceptionHelper: exceptionHelper.Object, stateMachine: stateMachine);
            service.ServicesWaitLimitForPartitionRun = TimeSpan.FromMilliseconds(800);
            MarkStartupPartitionRunDone(service);
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var stopwatch = Stopwatch.StartNew();
            var calledAtUtc = DateTime.UtcNow;

            var maintenanceLog = await service.PartitionDatabaseIfNeededAsync(cancellationTokenSource, TestContext.Current.CancellationToken);

            Assert.True(stopwatch.Elapsed >= service.ServicesWaitLimitForPartitionRun);
            Assert.NotNull(maintenanceLog);
            // The retry delay is measured from the record's end, so it must be when the run gave up, not when it began waiting.
            Assert.True(maintenanceLog.EndTimeUtc >= calledAtUtc + service.ServicesWaitLimitForPartitionRun, $"The failed run's EndTimeUtc {maintenanceLog.EndTimeUtc:O} is before the end of its wait.");
            Assert.False(maintenanceLog.Success);
            Assert.Equal((short)DBMaintenanceType.Partition.Id, maintenanceLog.MaintenanceTypeId);
            Assert.NotNull(maintenanceLog.EndTimeUtc);
            Assert.False(RunProceeded(exceptionHelper, PartitionFailed));
            Assert.Equal((StateReason.AdapterDatabaseMaintenance, false), stateMachine.StateReasonChanges[^1]);
            Assert.Equal("release", store.CallsSnapshot()[^1]);

            // Attempted again after the failed-run delay, measured from the record's end.
            var endTimeUtc = maintenanceLog.EndTimeUtc.Value;
            Assert.False(DatabasePartitioningSchedule.IsDue(true, maintenanceLog, endTimeUtc.AddMinutes(DatabasePartitioningSchedule.RetryDelayMinutesAfterFailure - 1)));
            Assert.True(DatabasePartitioningSchedule.IsDue(true, maintenanceLog, endTimeUtc.AddMinutes(DatabasePartitioningSchedule.RetryDelayMinutesAfterFailure)));
        }

        /// <summary>
        /// The limit on the periodic partition run's wait for the other services is longer than its cap on the publisher's,
        /// so that the cap takes effect first; and both are the documented values.
        /// </summary>
        [Fact]
        public void PeriodicPartitionRun_ServicesWaitLimit_IsFifteenMinutes_AndLongerThanThePublisherCap()
        {
            var defaults = new DatabaseMaintenanceService2(Mock.Of<IAdapterConfiguration>(), Mock.Of<IAdapterEnvironment<DbOServiceTracking2>>(), Mock.Of<IAdapterDatabaseObjectNames>(),
                new NoWaitAwaiter<DatabaseMaintenanceService2>(), Mock.Of<IDateTimeHelper>(), Mock.Of<IExceptionHelper>(), Mock.Of<IGenericEntityPersister<DbDBMaintenanceLog2>>(),
                Mock.Of<IServiceTracker<DbOServiceTracking2>>(), new RecordingStateMachine(), Mock.Of<IStringHelper>(), Mock.Of<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>(), Mock.Of<IGcapWriterStatusReporter>(),
                Mock.Of<IGcapManifestPurger>(), Mock.Of<IGcapMaintenanceRequestStore>(), Mock.Of<IAdapterStopTokens>());

            Assert.Equal(TimeSpan.FromMinutes(15), defaults.ServicesWaitLimitForPartitionRun);
            Assert.Equal(TimeSpan.FromMinutes(10), defaults.PublisherWaitCapForPartitionRun);
            Assert.Equal(TimeSpan.FromMinutes(5), defaults.WaitTimeoutForPausingOtherServices);
            Assert.True(defaults.ServicesWaitLimitForPartitionRun > defaults.PublisherWaitCapForPartitionRun);
        }

        /// <summary>
        /// A service to start through <see cref="DatabaseMaintenanceService2.StartAsync"/>, reading the adapter database
        /// through the <paramref name="connection"/>, on a provider that supports no partition statement.
        /// </summary>
        static DatabaseMaintenanceService2 CreateServiceToStart(StartReadsConnection connection, FirstIterationAwaiter awaiter, RecordingStateMachine stateMachine)
        {
            var context = new Mock<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>();
            context.Setup(unitOfWorkContext => unitOfWorkContext.ProviderType).Returns(DataAccessProviderType.NullValue);
            context.Setup(unitOfWorkContext => unitOfWorkContext.TimeoutSecondsForDatabaseTasks).Returns(30);
            context.Setup(unitOfWorkContext => unitOfWorkContext.GetConnection()).Returns(connection);
            context.Setup(unitOfWorkContext => unitOfWorkContext.CreateUnitOfWork(It.IsAny<Databases>())).Returns(() => new UnitOfWork(new FakeDbConnection("adapter", []), 30));
            var environment = new Mock<IAdapterEnvironment<DbOServiceTracking2>>();
            environment.Setup(adapterEnvironment => adapterEnvironment.AdapterMachineName).Returns(Machine);
            environment.Setup(adapterEnvironment => adapterEnvironment.AdapterVersion).Returns(new Version(1, 0));
            return new DatabaseMaintenanceService2(Mock.Of<IAdapterConfiguration>(), environment.Object, Mock.Of<IAdapterDatabaseObjectNames>(),
                awaiter, Mock.Of<IDateTimeHelper>(), Mock.Of<IExceptionHelper>(), Mock.Of<IGenericEntityPersister<DbDBMaintenanceLog2>>(),
                Mock.Of<IServiceTracker<DbOServiceTracking2>>(), stateMachine, Mock.Of<IStringHelper>(), context.Object, Mock.Of<IGcapWriterStatusReporter>(),
                new Mock<IGcapManifestPurger>(MockBehavior.Strict).Object, new Mock<IGcapMaintenanceRequestStore>(MockBehavior.Strict).Object, Mock.Of<IAdapterStopTokens>());
        }

        /// <summary>
        /// The service's first iteration runs the partition run at startup, which reads the partition info that
        /// <see cref="DatabaseMaintenanceService2.StartAsync"/> loads. The service used to start its iteration and only then
        /// load the partition info, so a partition info read slower than the iteration left the run reading a partition info
        /// not yet loaded, and its NullReferenceException stopped the adapter. Here, if the iteration has been started when
        /// the partition info is read, the read waits for that iteration to end. The provider supports no partition
        /// statement, so a run that has the partition info fails on the provider instead.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task StartAsync_LoadsThePartitionInfo_BeforeTheFirstIterationReadsIt()
        {
            var awaiter = new FirstIterationAwaiter();
            var stateMachine = new RecordingStateMachine();
            var connection = new StartReadsConnection();
            var service = CreateServiceToStart(connection, awaiter, stateMachine);
            connection.BeforePartitionInfoReturns = async () =>
            {
                // base.StartAsync sets ExecuteTask before it returns, so the iteration has been started if, and only if, it is set.
                if (service.ExecuteTask != null)
                {
#pragma warning disable VSTHRD003 // Avoid awaiting foreign Tasks: the awaiter's signal, which the service's iteration completes.
                    await awaiter.IterationEnded.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
#pragma warning restore VSTHRD003 // Avoid awaiting foreign Tasks
                }
            };

            try
            {
                await service.StartAsync(TestContext.Current.CancellationToken);
                await awaiter.IterationEnded.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
            }
            finally
            {
                await service.StopAsync(CancellationToken.None);
                service.Dispose();
            }

            var exception = Assert.Single(stateMachine.HandledExceptions);
            Assert.Equal("The provider type 'NullValue' is not supported.", exception.Message);
        }

        /// <summary>
        /// Without exactly one partition info row, <see cref="DatabaseMaintenanceService2.StartAsync"/> fails with the
        /// message that says so, and never starts the iteration, which could only fail on the missing partition info.
        /// </summary>
        [Theory(Timeout = 30000)]
        [InlineData(0, "No DbDBPartitionInfo2 record was found")]
        [InlineData(2, "More than one DbDBPartitionInfo2 record was found")]
        public async Task StartAsync_WithoutExactlyOnePartitionInfoRow_FailsWithoutStartingTheIteration(int partitionInfoRowCount, string expectedMessage)
        {
            var awaiter = new FirstIterationAwaiter();
            var stateMachine = new RecordingStateMachine();
            var service = CreateServiceToStart(new StartReadsConnection { PartitionInfoRowCount = partitionInfoRowCount }, awaiter, stateMachine);

            try
            {
                var startFailure = await Assert.ThrowsAsync<Exception>(() => service.StartAsync(TestContext.Current.CancellationToken));
                Assert.Contains(expectedMessage, startFailure.Message);
            }
            finally
            {
                await service.StopAsync(CancellationToken.None);
                service.Dispose();
            }

            Assert.Null(service.ExecuteTask);
            Assert.False(awaiter.IterationStarted.Task.IsCompleted);
            Assert.Empty(stateMachine.HandledExceptions);
        }

        /// <summary>
        /// The awaiter of a service started through <see cref="DatabaseMaintenanceService2.StartAsync"/>: it records when the
        /// first iteration begins and ends, and holds the service after that iteration until it is stopped.
        /// </summary>
        sealed class FirstIterationAwaiter : IBackgroundServiceAwaiter<DatabaseMaintenanceService2>
        {
            public TaskCompletionSource IterationStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource IterationEnded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public bool ServiceIsPausedForDatabaseMaintenance => false;
            public string ServiceName => nameof(DatabaseMaintenanceService2);

            public Task WaitForConfiguredIntervalAsync(TimeSpan delayTimeSpan, DelayIntervalType intervalType, CancellationToken cancellationToken, Func<bool> endEarlyCondition = null, TimeSpan minimumDelayBeforeEndingEarly = default)
            {
                IterationEnded.TrySetResult();
                return Task.Delay(Timeout.Infinite, cancellationToken);
            }

            public Task<bool> WaitForConnectivityRestorationIfNeededAsync(CancellationToken cancellationToken) => Task.FromResult(false);
            // A real delay: the callers rely on its length.
            public Task WaitForDelayAsync(TimeSpan delay, string waitDescription, CancellationToken cancellationToken) => Task.Delay(delay, cancellationToken);
            public Task WaitAsPausedDuringDatabaseMaintenanceAsync(Func<Task> startWait, string waitDescription, CancellationToken cancellationToken) => startWait();
            // Runs the call and nothing else: no pause, no hold.
            public async Task<bool> WaitForMyGeotabCallAsync(Func<Task> call, CancellationToken cancellationToken, bool holdAfterFailure = false) { await call(); return false; }
            public Task<TResult> WaitForMyGeotabCallAsync<TResult>(Func<Task<TResult>> call, CancellationToken cancellationToken, bool holdAfterFailure = false) => call();
            public Task WaitForDatabaseMaintenanceCompletionIfNeededAsync(CancellationToken cancellationToken) => Task.CompletedTask;

            public Task WaitForPrerequisiteServicesIfNeededAsync(List<AdapterService> prerequisiteServices, CancellationToken cancellationToken)
            {
                IterationStarted.TrySetResult();
                return Task.CompletedTask;
            }

            public Task WaitForPrerequisiteServiceToProcessEntitiesAsync(AdapterService prerequisiteService, CancellationToken cancellationToken) => Task.CompletedTask;
        }

        /// <summary>
        /// The adapter database as the service reads it when it starts: the partition info read returns
        /// <see cref="PartitionInfoRowCount"/> rows once <see cref="BeforePartitionInfoReturns"/> has completed, and every
        /// other read returns no rows.
        /// </summary>
        sealed class StartReadsConnection : DbConnection
        {
            public Func<Task> BeforePartitionInfoReturns { get; set; } = () => Task.CompletedTask;
            public int PartitionInfoRowCount { get; init; } = 1;

            public override string ConnectionString { get; set; } = "";
            public override string Database => "start-reads";
            public override string DataSource => "start-reads";
            public override string ServerVersion => "0";
            public override ConnectionState State => ConnectionState.Open;

            public override void ChangeDatabase(string databaseName) { }
            public override void Close() { }
            public override void Open() { }
            protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();
            protected override DbCommand CreateDbCommand() => new StartReadsCommand(this);

            sealed class StartReadsCommand(StartReadsConnection connection) : DbCommand
            {
                public override string CommandText { get; set; } = "";
                public override int CommandTimeout { get; set; }
                public override CommandType CommandType { get; set; }
                public override bool DesignTimeVisible { get; set; }
                public override UpdateRowSource UpdatedRowSource { get; set; }
                protected override DbConnection DbConnection { get => connection; set { } }
                protected override DbParameterCollection DbParameterCollection => throw new NotSupportedException("The reads pass no parameters.");
                protected override DbTransaction DbTransaction { get; set; }

                public override void Cancel() { }
                public override int ExecuteNonQuery() => throw new NotSupportedException();
                public override object ExecuteScalar() => throw new NotSupportedException();
                public override void Prepare() { }
                protected override DbParameter CreateDbParameter() => throw new NotSupportedException();
                protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => throw new NotSupportedException("The reads are asynchronous.");

                protected override async Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken)
                {
                    // Every result has a column, as a database's does: Dapper returns an array, not the list the service expects,
                    // for a result with none.
                    var rows = new DataTable();
                    rows.Columns.Add("id", typeof(long));
                    if (CommandText.Contains("DBPartitionInfo2"))
                    {
                        await connection.BeforePartitionInfoReturns();
                        rows.Columns.Add(nameof(DbDBPartitionInfo2.InitialMinDateTimeUTC), typeof(DateTime));
                        rows.Columns.Add(nameof(DbDBPartitionInfo2.InitialPartitionInterval), typeof(string));
                        rows.Columns.Add(nameof(DbDBPartitionInfo2.RecordCreationTimeUtc), typeof(DateTime));
                        for (var row = 1L; row <= connection.PartitionInfoRowCount; row++)
                        {
                            rows.Rows.Add(row, new DateTime(2026, 1, 1), "monthly", new DateTime(2026, 1, 1));
                        }
                    }
                    return rows.CreateDataReader();
                }
            }
        }
    }
}
