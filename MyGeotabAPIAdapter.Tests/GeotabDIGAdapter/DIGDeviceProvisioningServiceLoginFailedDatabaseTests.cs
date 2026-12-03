using Dapper;
using GeotabDIGAdapter;
using GeotabDIGAdapter.Services;
using Microsoft.Extensions.Hosting;
using Moq;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.EntityMappers;
using MyGeotabAPIAdapter.Database.EntityPersisters;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Logging;
using MyGeotabAPIAdapter.MyAdminAPI;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Tests.GeotabDIGAdapter.Core.MyAdminAPI.MyAdminAPIHelperDataPathCancellationTests;
using static MyGeotabAPIAdapter.Tests.UnitOfWorkPartialCommitDatabaseTests;
using DIGAwaiter = GeotabDIGAdapter.IBackgroundServiceAwaiter<GeotabDIGAdapter.Services.DeviceProvisioningService>;
using DIGAdapterEnvironment = GeotabDIGAdapter.IAdapterEnvironment<MyGeotabAPIAdapter.Database.Models.DbGdaOServiceTracking>;
using DIGDelayIntervalType = GeotabDIGAdapter.DelayIntervalType;
using DIGServiceTracker = GeotabDIGAdapter.IServiceTracker<MyGeotabAPIAdapter.Database.Models.DbGdaOServiceTracking>;
using DIGStateMachine = GeotabDIGAdapter.StateMachine<MyGeotabAPIAdapter.Database.Models.DbGdaMiddlewareVersionInfo>;
using DIGStateReason = GeotabDIGAdapter.StateReason;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Runs the Geotab DIG Adapter's <see cref="DeviceProvisioningService"/> against a real database, with the real MyAdmin
    /// helper and a real state machine, while MyAdmin rejects the re-login that a session expiry starts, as it does after the
    /// account's password has been changed. The devices were fine, so none may be recorded as failed: they must stay queued,
    /// the state machine must put MyAdmin into the login-failed state, and the next iteration must skip its work while still
    /// refreshing the service's tracking record, which the services that depend on this one check.
    /// <para>
    /// Opt-in, because each test needs a database it may change: set GEOTABDIGADAPTER_TEST_POSTGRESQL_CONNECTIONSTRING
    /// and/or GEOTABDIGADAPTER_TEST_SQLSERVER_CONNECTIONSTRING to the connection string of a scratch database holding the
    /// current gda schema. Without a connection string, a test is skipped. A test refuses to run if the provisioning queue
    /// holds any record, which the service would claim too. It adds queue records with ThirdPartyIds of its own, and
    /// deletes every row carrying them from the queue, its fail table and the provisioned devices afterwards.
    /// </para>
    /// </summary>
    [Collection(nameof(DIGOrchestratorStopTestCollection))]
    public class DIGDeviceProvisioningServiceLoginFailedDatabaseTests
    {
        static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(30);

        /// <summary>
        /// An awaiter with no prerequisite services and no database maintenance to wait for. The service is internal, so
        /// Moq can't stand in for an awaiter of it.
        /// </summary>
        sealed class NoPrerequisiteAwaiter : DIGAwaiter
        {
            public bool ServiceIsPausedForDatabaseMaintenance => false;
            public string ServiceName => nameof(DeviceProvisioningService);
            public Task WaitForConfiguredIntervalAsync(TimeSpan delayTimeSpan, DIGDelayIntervalType intervalType, CancellationToken cancellationToken) => Task.Delay(delayTimeSpan, cancellationToken);
            public Task<bool> WaitForConnectivityRestorationIfNeededAsync(CancellationToken cancellationToken) => Task.FromResult(false);
            public Task WaitForDatabaseMaintenanceCompletionIfNeededAsync(CancellationToken cancellationToken) => Task.CompletedTask;
            public Task WaitForPrerequisiteServicesIfNeededAsync(List<DIGAdapterService> prerequisiteServices, CancellationToken cancellationToken) => Task.CompletedTask;
            public Task WaitForPrerequisiteServiceToProcessEntitiesAsync(DIGAdapterService prerequisiteService, CancellationToken cancellationToken) => Task.CompletedTask;
            public Task<TResult> WaitForMyAdminCallAsync<TResult>(Func<Task<TResult>> call, CancellationToken cancellationToken, bool holdAfterFailure = false) => call();
            public Task<TResult> WaitForDIGCallAsync<TResult>(Func<Task<TResult>> call, CancellationToken cancellationToken, bool holdAfterFailure = false) => call();
            public Task WriteDuringMyAdminCallAsync(Func<Task> write, CancellationToken cancellationToken, bool writeIfStopped = false) => write();
        }

        static string DigConnectionStringOrSkip(string provider)
        {
            var variable = provider == "PostgreSQL" ? "GEOTABDIGADAPTER_TEST_POSTGRESQL_CONNECTIONSTRING" : "GEOTABDIGADAPTER_TEST_SQLSERVER_CONNECTIONSTRING";
            var connectionString = Environment.GetEnvironmentVariable(variable);
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                Assert.Skip($"Set {variable} to the connection string of a scratch database holding the gda schema to run this test.");
            }
            return connectionString;
        }

        /// <summary>
        /// Adds <paramref name="deviceCount"/> queue records, a second apart in creation time so that the service claims them
        /// in order, after checking that the queue holds no other record.
        /// </summary>
        static async Task<IReadOnlyList<string>> QueueDevicesAsync(string provider, string connectionString, int deviceCount)
        {
            using var connection = OpenConnection(provider, connectionString);
            var queuedRecords = await connection.ExecuteScalarAsync<long>(Sql(provider,
                @"SELECT COUNT(*) FROM gda.""Q_ProvisionDevices"";",
                "SELECT COUNT(*) FROM [gda].[Q_ProvisionDevices];"));
            Assert.True(queuedRecords == 0, $"The provisioning queue holds {queuedRecords} record(s), which the service would claim too. Point the tests at a scratch database.");

            var runId = Guid.NewGuid().ToString("N")[..12];
            var thirdPartyIds = Enumerable.Range(1, deviceCount).Select(device => $"loginfailed-{runId}-{device}").ToList();
            var createdUtc = DateTime.UtcNow.AddMinutes(-1);
            foreach (var thirdPartyId in thirdPartyIds)
            {
                await connection.ExecuteAsync(Sql(provider,
                    @"INSERT INTO gda.""Q_ProvisionDevices"" (""ThirdPartyId"", ""ProductId"", ""RecordCreationTimeUtc"", ""RecordLastChangedUtc"") VALUES (@ThirdPartyId, 1, @CreatedUtc, @CreatedUtc);",
                    "INSERT INTO [gda].[Q_ProvisionDevices] (ThirdPartyId, ProductId, RecordCreationTimeUtc, RecordLastChangedUtc) VALUES (@ThirdPartyId, 1, @CreatedUtc, @CreatedUtc);"),
                    new { ThirdPartyId = thirdPartyId, CreatedUtc = DateTime.SpecifyKind(createdUtc, DateTimeKind.Unspecified) });
                createdUtc = createdUtc.AddSeconds(1);
            }
            return thirdPartyIds;
        }

        static async Task<List<string>> SelectThirdPartyIdsAsync(string provider, string connectionString, string postgreSqlTable, string sqlServerTable, IReadOnlyList<string> thirdPartyIds)
        {
            using var connection = OpenConnection(provider, connectionString);
            var rows = await connection.QueryAsync<string>(Sql(provider,
                $@"SELECT ""ThirdPartyId"" FROM {postgreSqlTable} WHERE ""ThirdPartyId"" = ANY(@ThirdPartyIds) ORDER BY ""ThirdPartyId"";",
                $"SELECT ThirdPartyId FROM {sqlServerTable} WHERE ThirdPartyId IN @ThirdPartyIds ORDER BY ThirdPartyId;"),
                new { ThirdPartyIds = thirdPartyIds.ToArray() });
            return rows.ToList();
        }

        static async Task<int> CountClaimedAsync(string provider, string connectionString, IReadOnlyList<string> thirdPartyIds)
        {
            using var connection = OpenConnection(provider, connectionString);
            return await connection.ExecuteScalarAsync<int>(Sql(provider,
                @"SELECT COUNT(*) FROM gda.""Q_ProvisionDevices"" WHERE ""ThirdPartyId"" = ANY(@ThirdPartyIds) AND ""ProcessingStatus"" <> 0;",
                "SELECT COUNT(*) FROM [gda].[Q_ProvisionDevices] WHERE ThirdPartyId IN @ThirdPartyIds AND ProcessingStatus <> 0;"),
                new { ThirdPartyIds = thirdPartyIds.ToArray() });
        }

        static async Task DeleteRowsAsync(string provider, string connectionString, IReadOnlyList<string> thirdPartyIds)
        {
            using var connection = OpenConnection(provider, connectionString);
            foreach (var (postgreSqlTable, sqlServerTable) in new[]
            {
                (@"gda.""Q_ProvisionDevices""", "[gda].[Q_ProvisionDevices]"),
                (@"gda.""Q_ProvisionDevicesFail""", "[gda].[Q_ProvisionDevicesFail]"),
                (@"gda.""ProvisionedDevices""", "[gda].[ProvisionedDevices]"),
            })
            {
                await connection.ExecuteAsync(Sql(provider,
                    $@"DELETE FROM {postgreSqlTable} WHERE ""ThirdPartyId"" = ANY(@ThirdPartyIds);",
                    $"DELETE FROM {sqlServerTable} WHERE ThirdPartyId IN @ThirdPartyIds;"),
                    new { ThirdPartyIds = thirdPartyIds.ToArray() });
            }
        }

        /// <summary>
        /// Runs the service's <c>ExecuteAsync</c>, as the host does, with the host's stopping token.
        /// </summary>
        static Task RunAsync(DeviceProvisioningService service, CancellationToken stoppingToken)
        {
            var executeAsync = typeof(BackgroundService).GetMethod("ExecuteAsync", BindingFlags.Instance | BindingFlags.NonPublic);
            return (Task)executeAsync.Invoke(service, [stoppingToken]);
        }

        /// <summary>
        /// MyAdmin answers the first device's provisioning that its session has expired, and rejects the re-login. Neither
        /// device is recorded as failed or provisioned; both stay queued; the state machine holds MyAdminLoginFailed; the
        /// second device is never sent; and the next iteration skips, logging why once, while refreshing the service's
        /// tracking record.
        /// </summary>
        [Theory(Timeout = 120000)]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task ARejectedReLogin_WhileProvisioning_KeepsTheDevicesQueued_AndTheNextIterationSkips_KeepingItsTrackingCurrent(string provider)
        {
            var connectionString = DigConnectionStringOrSkip(provider);
            var thirdPartyIds = await QueueDevicesAsync(provider, connectionString, deviceCount: 2);
            try
            {
                using var standIn = new MyAdminStandIn { Data = MyAdminStandIn.Behaviour.SessionExpired, LaterAuth = MyAdminStandIn.Behaviour.RejectLogin };
                var myAdminAPIHelper = new MyAdminAPIHelper(new MyAdminExceptionHelper());
                await myAdminAPIHelper.AuthenticateMyAdminAPIAsync(standIn.Endpoint, "user", "password", cancellationToken: TestContext.Current.CancellationToken);

                var configuration = new Mock<IDIGAdapterConfiguration>();
                configuration.Setup(adapterConfiguration => adapterConfiguration.TimeoutSecondsForDIGTasks).Returns(30);
                configuration.Setup(adapterConfiguration => adapterConfiguration.DeviceProvisioningServiceMaxClaimAttempts).Returns(5);
                var stateMachine = new DIGStateMachine(configuration.Object, Array.Empty<ServiceOptions>());
                stateMachine.SetStateReason(DIGStateReason.ApplicationNotInitialized, false);

                int trackingUpdates = 0;
                var serviceTracker = new Mock<DIGServiceTracker>();
                serviceTracker
                    .Setup(tracker => tracker.UpdateDbOServiceTrackingRecordAsync(It.IsAny<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>(), DIGAdapterService.DeviceProvisioningService,
                        It.IsAny<DateTime?>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()))
                    .Callback(() => Interlocked.Increment(ref trackingUpdates))
                    .Returns(Task.CompletedTask);

                using var adapterStopTokens = new AdapterStopTokens();
                var service = new DeviceProvisioningService(configuration.Object, adapterStopTokens, new DIGAdapterDatabaseObjectNames(), Mock.Of<DIGAdapterEnvironment>(),
                    new NoPrerequisiteAwaiter(), new ExceptionHelper(), myAdminAPIHelper, serviceTracker.Object, stateMachine, CreateContext(provider, connectionString),
                    new GenericEntityPersister<DbGdaQProvisionDevice>(new EntityPersistenceLogger()),
                    new GenericEntityPersister<DbGdaQProvisionDeviceFail>(new EntityPersistenceLogger()),
                    new GenericEntityPersister<DbGdaProvisionedDevice>(new EntityPersistenceLogger()),
                    new DbGdaQProvisionDeviceDbGdaProvisionedDeviceEntityMapper(),
                    new DbGdaQProvisionDeviceDbGdaQProvisionDeviceFailEntityMapper());
                using var hostStoppingTokenSource = new CancellationTokenSource();
                using var logCapture = new DIGStopLogCapture("*");

                var run = RunAsync(service, hostStoppingTokenSource.Token);
                var deadline = DateTime.UtcNow + WaitTimeout;
                while (!(stateMachine.IsStateReasonActive(DIGStateReason.MyAdminLoginFailed) && Volatile.Read(ref trackingUpdates) >= 1
                    && logCapture.Events.Any(logEvent => logEvent.StartsWith("Warn|") && logEvent.Contains("is skipping its work: the MyAdmin API login failed"))))
                {
                    Assert.False(run.IsCompleted, $"The service ended as {run.Status}: {run.Exception?.GetBaseException().Message}");
                    Assert.True(DateTime.UtcNow < deadline, $"Timed out waiting for the skipping iteration (reason active: {stateMachine.IsStateReasonActive(DIGStateReason.MyAdminLoginFailed)}, tracking updates: {Volatile.Read(ref trackingUpdates)}).");
                    await Task.Delay(100, TestContext.Current.CancellationToken);
                }

                adapterStopTokens.SignalStop();
                var stopException = await Record.ExceptionAsync(() => run.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken));
                Assert.True(stopException is OperationCanceledException, $"The service did not end cancelled: {stopException?.GetType().Name ?? "it ended without an exception"}.");

                Assert.Equal(thirdPartyIds.OrderBy(thirdPartyId => thirdPartyId, StringComparer.Ordinal).ToList(),
                    await SelectThirdPartyIdsAsync(provider, connectionString, @"gda.""Q_ProvisionDevices""", "[gda].[Q_ProvisionDevices]", thirdPartyIds));
                // The batch's devices were released, not left claimed until their claim goes stale.
                Assert.Equal(0, await CountClaimedAsync(provider, connectionString, thirdPartyIds));
                Assert.Empty(await SelectThirdPartyIdsAsync(provider, connectionString, @"gda.""Q_ProvisionDevicesFail""", "[gda].[Q_ProvisionDevicesFail]", thirdPartyIds));
                Assert.Empty(await SelectThirdPartyIdsAsync(provider, connectionString, @"gda.""ProvisionedDevices""", "[gda].[ProvisionedDevices]", thirdPartyIds));
                Assert.True(stateMachine.IsStateReasonActive(DIGStateReason.MyAdminLoginFailed));
                Assert.False(stateMachine.IsStateReasonActive(DIGStateReason.MyAdminNotAvailable));
                Assert.Equal(1, standIn.DataCount);
                Assert.Equal(2, standIn.AuthCount);
                Assert.Single(logCapture.Events, logEvent => logEvent.StartsWith("Warn|") && logEvent.Contains("is skipping its work: the MyAdmin API login failed"));
                Assert.DoesNotContain(logCapture.Events, logEvent => logEvent.StartsWith("Fatal|"));
            }
            finally
            {
                await DeleteRowsAsync(provider, connectionString, thirdPartyIds);
            }
        }
    }
}
