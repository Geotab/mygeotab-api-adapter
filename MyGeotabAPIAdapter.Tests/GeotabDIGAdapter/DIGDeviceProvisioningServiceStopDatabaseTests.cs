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
using MyGeotabAPIAdapter.Exceptions;
using MyGeotabAPIAdapter.Logging;
using MyGeotabAPIAdapter.MyAdminAPI;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Tests.UnitOfWorkPartialCommitDatabaseTests;
using DIGAwaiter = GeotabDIGAdapter.IBackgroundServiceAwaiter<GeotabDIGAdapter.Services.DeviceProvisioningService>;
using DIGAdapterEnvironment = GeotabDIGAdapter.IAdapterEnvironment<MyGeotabAPIAdapter.Database.Models.DbGdaOServiceTracking>;
using DIGDelayIntervalType = GeotabDIGAdapter.DelayIntervalType;
using DIGState = GeotabDIGAdapter.State;
using DIGStateReason = GeotabDIGAdapter.StateReason;
using DIGServiceTracker = GeotabDIGAdapter.IServiceTracker<MyGeotabAPIAdapter.Database.Models.DbGdaOServiceTracking>;
using DIGStateMachine = GeotabDIGAdapter.IStateMachine<MyGeotabAPIAdapter.Database.Models.DbGdaMiddlewareVersionInfo>;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Stops the Geotab DIG Adapter's <see cref="DeviceProvisioningService"/> while MyAdmin is provisioning a device, and
    /// checks what the database holds afterwards. The service runs against a real database, with its real persisters,
    /// mappers and unit of work, and a stand-in for the MyAdmin helper that answers each provisioning after a delay and,
    /// like the real helper, starts no request once the caller's token is cancelled and ends a request when the request's
    /// token is cancelled. The stop is the adapter's: <see cref="AdapterStopTokens.SignalStop"/>.
    /// <para>
    /// A provisioning that returns within the grace period must be recorded, because MyAdmin has provisioned the device:
    /// the write that records it takes the grace token, not the stop token. One still under way when the grace period
    /// ends is cancelled, and its queue record kept.
    /// </para>
    /// <para>
    /// Opt-in, because each test needs a database it may change: set GEOTABDIGADAPTER_TEST_POSTGRESQL_CONNECTIONSTRING
    /// and/or GEOTABDIGADAPTER_TEST_SQLSERVER_CONNECTIONSTRING to the connection string of a scratch database holding the
    /// current gda schema. Without a connection string, a test is skipped. A test refuses to run if the provisioning queue
    /// holds any record, which the service would claim too. It adds queue records with ThirdPartyIds of its own, and
    /// deletes every row carrying them from the queue, its fail table and the provisioned devices afterwards.
    /// </para>
    /// </summary>
    [Collection(nameof(DIGOrchestratorStopTestCollection))]
    public class DIGDeviceProvisioningServiceStopDatabaseTests
    {
        static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(30);

        /// <summary>
        /// The provisioning queue records a test adds, and the cleanup of every row carrying their ThirdPartyIds.
        /// </summary>
        sealed class ProvisioningQueue : IAsyncDisposable
        {
            readonly string provider;
            readonly string connectionString;

            ProvisioningQueue(string provider, string connectionString, IReadOnlyList<string> thirdPartyIds)
            {
                this.provider = provider;
                this.connectionString = connectionString;
                ThirdPartyIds = thirdPartyIds;
            }

            /// <summary>
            /// The ThirdPartyIds of the queued devices, in the order the service claims them.
            /// </summary>
            public IReadOnlyList<string> ThirdPartyIds { get; }

            public static async Task<ProvisioningQueue> CreateAsync(string provider, string connectionString, int deviceCount)
            {
                using var connection = OpenConnection(provider, connectionString);
                var queuedRecords = await connection.ExecuteScalarAsync<long>(Sql(provider,
                    @"SELECT COUNT(*) FROM gda.""Q_ProvisionDevices"";",
                    "SELECT COUNT(*) FROM [gda].[Q_ProvisionDevices];"));
                Assert.True(queuedRecords == 0, $"The provisioning queue holds {queuedRecords} record(s), which the service would claim too. Point the tests at a scratch database.");

                var runId = Guid.NewGuid().ToString("N")[..12];
                var thirdPartyIds = Enumerable.Range(1, deviceCount).Select(device => $"stoptest-{runId}-{device}").ToList();
                var queue = new ProvisioningQueue(provider, connectionString, thirdPartyIds);
                // One at a time, a second apart in creation time, so that the service claims them in this order.
                var createdUtc = DateTime.UtcNow.AddMinutes(-1);
                foreach (var thirdPartyId in thirdPartyIds)
                {
                    await connection.ExecuteAsync(Sql(provider,
                        @"INSERT INTO gda.""Q_ProvisionDevices"" (""ThirdPartyId"", ""ProductId"", ""RecordCreationTimeUtc"", ""RecordLastChangedUtc"") VALUES (@ThirdPartyId, 1, @CreatedUtc, @CreatedUtc);",
                        "INSERT INTO [gda].[Q_ProvisionDevices] (ThirdPartyId, ProductId, RecordCreationTimeUtc, RecordLastChangedUtc) VALUES (@ThirdPartyId, 1, @CreatedUtc, @CreatedUtc);"),
                        new { ThirdPartyId = thirdPartyId, CreatedUtc = DateTime.SpecifyKind(createdUtc, DateTimeKind.Unspecified) });
                    createdUtc = createdUtc.AddSeconds(1);
                }
                return queue;
            }

            public async Task<List<string>> QueuedAsync() => await SelectThirdPartyIdsAsync(@"gda.""Q_ProvisionDevices""", "[gda].[Q_ProvisionDevices]");

            public async Task<List<string>> FailedAsync() => await SelectThirdPartyIdsAsync(@"gda.""Q_ProvisionDevicesFail""", "[gda].[Q_ProvisionDevicesFail]");

            public async Task<List<(string ThirdPartyId, string GeotabSerialNumber)>> ProvisionedAsync()
            {
                using var connection = OpenConnection(provider, connectionString);
                var rows = await connection.QueryAsync<(string, string)>(Sql(provider,
                    @"SELECT ""ThirdPartyId"", ""GeotabSerialNumber"" FROM gda.""ProvisionedDevices"" WHERE ""ThirdPartyId"" = ANY(@ThirdPartyIds) ORDER BY ""ThirdPartyId"";",
                    "SELECT ThirdPartyId, GeotabSerialNumber FROM [gda].[ProvisionedDevices] WHERE ThirdPartyId IN @ThirdPartyIds ORDER BY ThirdPartyId;"),
                    new { ThirdPartyIds = ThirdPartyIds.ToArray() });
                return rows.ToList();
            }

            async Task<List<string>> SelectThirdPartyIdsAsync(string postgreSqlTable, string sqlServerTable)
            {
                using var connection = OpenConnection(provider, connectionString);
                var rows = await connection.QueryAsync<string>(Sql(provider,
                    $@"SELECT ""ThirdPartyId"" FROM {postgreSqlTable} WHERE ""ThirdPartyId"" = ANY(@ThirdPartyIds) ORDER BY ""ThirdPartyId"";",
                    $"SELECT ThirdPartyId FROM {sqlServerTable} WHERE ThirdPartyId IN @ThirdPartyIds ORDER BY ThirdPartyId;"),
                    new { ThirdPartyIds = ThirdPartyIds.ToArray() });
                return rows.ToList();
            }

            public async ValueTask DisposeAsync()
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
                        new { ThirdPartyIds = ThirdPartyIds.ToArray() });
                }
            }
        }

        /// <summary>
        /// Stands in for the MyAdmin helper: answers each provisioning with success after <see cref="Delay"/> or, when
        /// <see cref="RejectedBeforeProcessing"/> is set, answers the request with a rate-limit rejection (the send hooks'
        /// <c>AfterRejectedBeforeProcessingAsync</c>) and then backs off until the request's token is cancelled.
        /// </summary>
        sealed class MyAdminStandIn
        {
            int requestsStarted;

            public MyAdminStandIn(TimeSpan delay)
            {
                Delay = delay;
                Helper = new Mock<IMyAdminAPIHelper>();
                Helper
                    .Setup(helper => helper.ProvisionDeviceToAccountAsync(It.IsAny<DbGdaQProvisionDevice>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<CancellationToken>(), It.IsAny<ProvisioningSendHooks>()))
                    .Returns((DbGdaQProvisionDevice device, int _, CancellationToken cancellationToken, CancellationToken requestCancellationToken, ProvisioningSendHooks sendHooks) => ProvisionAsync(device, cancellationToken, requestCancellationToken, sendHooks));
            }

            public TimeSpan Delay { get; }
            public bool RejectedBeforeProcessing { get; init; }
            public Mock<IMyAdminAPIHelper> Helper { get; }
            public int RequestsStarted => Volatile.Read(ref requestsStarted);
            public TaskCompletionSource FirstRequestStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public static string SerialNumberFor(string thirdPartyId) => "G9" + thirdPartyId[^4..].ToUpperInvariant().Replace("-", "0");

            async Task<ProvisionDeviceResult> ProvisionAsync(DbGdaQProvisionDevice device, CancellationToken cancellationToken, CancellationToken requestCancellationToken, ProvisioningSendHooks sendHooks)
            {
                // Like the real helper: no request once the caller's token is cancelled, the caller's step before the request
                // first (a failure of it, wrapped, sends nothing), and the request itself ends only with the request's token.
                cancellationToken.ThrowIfCancellationRequested();
                if (sendHooks != null)
                {
                    try
                    {
                        await sendHooks.BeforeSendAsync(cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        throw new MyAdminProvisioningRequestNotSentException(device.ThirdPartyId, exception);
                    }
                }
                Interlocked.Increment(ref requestsStarted);
                if (RejectedBeforeProcessing)
                {
                    // MyAdmin did not process the request, so the helper clears the "sent" mark and waits to try again.
                    await sendHooks.AfterRejectedBeforeProcessingAsync();
                    FirstRequestStarted.TrySetResult();
                    await Task.Delay(Timeout.Infinite, requestCancellationToken);
                }
                FirstRequestStarted.TrySetResult();
                await Task.Delay(Delay, requestCancellationToken);
                return new ProvisionDeviceResult { IsSuccess = true, GeotabSerialNumber = SerialNumberFor(device.ThirdPartyId) };
            }
        }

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

        /// <summary>
        /// A state machine with no active state reason, which the service only tells about exceptions.
        /// </summary>
        sealed class NormalStateMachine : DIGStateMachine
        {
            public DIGState CurrentState => DIGState.Normal;
            public string Id => "test";
            public IReadOnlyCollection<DIGStateReason> GetActiveStateReasons() => Array.Empty<DIGStateReason>();
            public string GetServicesNotYetPausedForDbMaintenance() => string.Empty;
            public string GetServicesNotYetRegistered() => string.Empty;
            public IReadOnlyDictionary<string, bool> GetServicePauseStatuses() => new Dictionary<string, bool>();
            public void HandleException(Exception exception, NLogLogLevelName logLevel) { }
            public Task<bool> IsAdapterDatabaseAccessibleAsync(IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context) => Task.FromResult(true);
            public bool IsStateReasonActive(DIGStateReason stateReason) => false;
            public void RegisterService(string serviceName, bool participateInDatabaseMaintenancePauses) { }
            public void SetStateReason(DIGStateReason stateReason, bool isActive) { }
            public void UpdateServicePauseStatus(string serviceName, bool isPaused) { }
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
        /// Creates the service as the adapter's dependency injection does, with the real database pieces, the MyAdmin
        /// stand-in, and stand-ins for the parts that don't touch the provisioning: no prerequisite or maintenance wait, and a
        /// service tracker that records nothing.
        /// </summary>
        static DeviceProvisioningService CreateService(string provider, string connectionString, MyAdminStandIn myAdmin, AdapterStopTokens adapterStopTokens)
        {
            var configuration = new Mock<IDIGAdapterConfiguration>();
            configuration.Setup(adapterConfiguration => adapterConfiguration.TimeoutSecondsForDIGTasks).Returns(30);
            configuration.Setup(adapterConfiguration => adapterConfiguration.DeviceProvisioningServiceMaxClaimAttempts).Returns(5);

            var serviceTracker = new Mock<DIGServiceTracker>();
            serviceTracker
                .Setup(tracker => tracker.UpdateDbOServiceTrackingRecordAsync(It.IsAny<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>(), It.IsAny<DIGAdapterService>(),
                    It.IsAny<DateTime?>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);

            return new DeviceProvisioningService(configuration.Object, adapterStopTokens, new DIGAdapterDatabaseObjectNames(), Mock.Of<DIGAdapterEnvironment>(),
                new NoPrerequisiteAwaiter(), new ExceptionHelper(), myAdmin.Helper.Object, serviceTracker.Object, new NormalStateMachine(), CreateContext(provider, connectionString),
                new GenericEntityPersister<DbGdaQProvisionDevice>(new EntityPersistenceLogger()),
                new GenericEntityPersister<DbGdaQProvisionDeviceFail>(new EntityPersistenceLogger()),
                new GenericEntityPersister<DbGdaProvisionedDevice>(new EntityPersistenceLogger()),
                new DbGdaQProvisionDeviceDbGdaProvisionedDeviceEntityMapper(),
                new DbGdaQProvisionDeviceDbGdaQProvisionDeviceFailEntityMapper());
        }

        /// <summary>
        /// Runs the service's <c>ExecuteAsync</c>, as the host does, with the host's stopping token.
        /// </summary>
        static Task RunAsync(DeviceProvisioningService service, CancellationToken stoppingToken)
        {
            var executeAsync = typeof(BackgroundService).GetMethod("ExecuteAsync", BindingFlags.Instance | BindingFlags.NonPublic);
            return (Task)executeAsync.Invoke(service, [stoppingToken]);
        }

        static async Task AssertEndsCanceledAsync(Task run, TimeSpan limit, CancellationToken testCancellationToken)
        {
            var exception = await Record.ExceptionAsync(() => run.WaitAsync(limit, testCancellationToken));
            Assert.True(exception is OperationCanceledException, $"The service did not end cancelled within {limit.TotalSeconds:0} seconds: {exception?.GetType().Name ?? "it ended without an exception"}.");
            Assert.True(run.IsCanceled, $"The service's task is {run.Status}, not Canceled.");
        }

        /// <summary>
        /// MyAdmin answers 2 seconds after the stop, within the grace period: the provisioning is recorded and the device's
        /// queue record deleted, the next device isn't attempted, its queue record is kept, nothing is recorded as failed,
        /// and nothing is logged as an error.
        /// </summary>
        [Theory(Timeout = 120000)]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task AStop_WhileMyAdminProvisionsADevice_AnsweringWithinTheGracePeriod_RecordsTheProvisioning_AndAttemptsNoOtherDevice(string provider)
        {
            var connectionString = DigConnectionStringOrSkip(provider);
            await using var queue = await ProvisioningQueue.CreateAsync(provider, connectionString, deviceCount: 2);
            var myAdmin = new MyAdminStandIn(TimeSpan.FromSeconds(2));
            using var adapterStopTokens = new AdapterStopTokens();
            var service = CreateService(provider, connectionString, myAdmin, adapterStopTokens);
            using var hostStoppingTokenSource = new CancellationTokenSource();
            using var logCapture = new DIGStopLogCapture("*");

            var run = RunAsync(service, hostStoppingTokenSource.Token);
            await myAdmin.FirstRequestStarted.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);
            adapterStopTokens.SignalStop();

            await AssertEndsCanceledAsync(run, WaitTimeout, TestContext.Current.CancellationToken);
            Assert.Equal(1, myAdmin.RequestsStarted);
            var first = queue.ThirdPartyIds[0];
            var second = queue.ThirdPartyIds[1];
            Assert.Equal([(first, MyAdminStandIn.SerialNumberFor(first))], await queue.ProvisionedAsync());
            Assert.Equal([second], await queue.QueuedAsync());
            Assert.Empty(await queue.FailedAsync());
            Assert.DoesNotContain(logCapture.Events, logEvent => logEvent.StartsWith("Error|") || logEvent.StartsWith("Fatal|"));
        }

        /// <summary>
        /// MyAdmin takes longer than the grace period: the request is cancelled when the grace period ends, about 10 seconds
        /// after the stop, and the service ends then. Both queue records are kept, nothing is recorded as provisioned or
        /// failed, a warning names the device, and nothing is logged as an error.
        /// </summary>
        [Theory(Timeout = 120000)]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task AStop_WhileMyAdminProvisionsADevice_AnsweringAfterTheGracePeriod_CancelsTheRequestWhenItEnds_AndKeepsTheQueue(string provider)
        {
            var connectionString = DigConnectionStringOrSkip(provider);
            await using var queue = await ProvisioningQueue.CreateAsync(provider, connectionString, deviceCount: 2);
            var myAdmin = new MyAdminStandIn(TimeSpan.FromSeconds(12));
            using var adapterStopTokens = new AdapterStopTokens();
            var service = CreateService(provider, connectionString, myAdmin, adapterStopTokens);
            using var hostStoppingTokenSource = new CancellationTokenSource();
            using var logCapture = new DIGStopLogCapture("*");

            var run = RunAsync(service, hostStoppingTokenSource.Token);
            await myAdmin.FirstRequestStarted.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);
            var stopwatch = Stopwatch.StartNew();
            adapterStopTokens.SignalStop();

            await AssertEndsCanceledAsync(run, WaitTimeout, TestContext.Current.CancellationToken);
            var stopDuration = stopwatch.Elapsed;
            Assert.True(stopDuration >= AdapterStopTokens.GracePeriod - TimeSpan.FromMilliseconds(500) && stopDuration < AdapterStopTokens.GracePeriod + TimeSpan.FromSeconds(1.5),
                $"The service ended {stopDuration.TotalSeconds:0.0} s after the stop, not when the grace period ended.");
            Assert.Equal(1, myAdmin.RequestsStarted);
            Assert.Empty(await queue.ProvisionedAsync());
            Assert.Equal(queue.ThirdPartyIds.OrderBy(thirdPartyId => thirdPartyId, StringComparer.Ordinal).ToList(), await queue.QueuedAsync());
            Assert.Empty(await queue.FailedAsync());
            Assert.Contains(logCapture.Events, logEvent => logEvent.StartsWith("Warn|") && logEvent.Contains(queue.ThirdPartyIds[0]) && logEvent.Contains("grace period ended"));
            Assert.DoesNotContain(logCapture.Events, logEvent => logEvent.StartsWith("Error|") || logEvent.StartsWith("Fatal|"));
        }

        /// <summary>
        /// MyAdmin rejects the request before processing it (rate limiting) and the helper is backing off to try again when
        /// the grace period ends: the request was not in progress in MyAdmin, so nothing is logged to say that it may
        /// already have provisioned the device. Both queue records are kept, nothing is recorded as provisioned or failed.
        /// </summary>
        [Theory(Timeout = 120000)]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task AStop_DuringTheBackOffAfterMyAdminRejectedARequest_EndsWhenTheGracePeriodEnds_WithoutSayingMyAdminMayHaveProvisionedTheDevice(string provider)
        {
            var connectionString = DigConnectionStringOrSkip(provider);
            await using var queue = await ProvisioningQueue.CreateAsync(provider, connectionString, deviceCount: 2);
            var myAdmin = new MyAdminStandIn(TimeSpan.Zero) { RejectedBeforeProcessing = true };
            using var adapterStopTokens = new AdapterStopTokens();
            var service = CreateService(provider, connectionString, myAdmin, adapterStopTokens);
            using var hostStoppingTokenSource = new CancellationTokenSource();
            using var logCapture = new DIGStopLogCapture("*");

            var run = RunAsync(service, hostStoppingTokenSource.Token);
            await myAdmin.FirstRequestStarted.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);
            adapterStopTokens.SignalStop();

            await AssertEndsCanceledAsync(run, WaitTimeout, TestContext.Current.CancellationToken);
            Assert.Equal(1, myAdmin.RequestsStarted);
            Assert.Empty(await queue.ProvisionedAsync());
            Assert.Equal(queue.ThirdPartyIds.OrderBy(thirdPartyId => thirdPartyId, StringComparer.Ordinal).ToList(), await queue.QueuedAsync());
            Assert.Empty(await queue.FailedAsync());
            Assert.DoesNotContain(logCapture.Events, logEvent => logEvent.Contains("was still in progress in MyAdmin") || logEvent.Contains("may already have provisioned"));
            Assert.DoesNotContain(logCapture.Events, logEvent => logEvent.StartsWith("Error|") || logEvent.StartsWith("Fatal|"));
        }
    }
}
