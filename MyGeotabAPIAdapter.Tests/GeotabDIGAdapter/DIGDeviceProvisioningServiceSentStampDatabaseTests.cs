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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Tests.UnitOfWorkPartialCommitDatabaseTests;
using DIGAwaiter = GeotabDIGAdapter.IBackgroundServiceAwaiter<GeotabDIGAdapter.Services.DeviceProvisioningService>;
using DIGAdapterEnvironment = GeotabDIGAdapter.IAdapterEnvironment<MyGeotabAPIAdapter.Database.Models.DbGdaOServiceTracking>;
using DIGDelayIntervalType = GeotabDIGAdapter.DelayIntervalType;
using DIGServiceTracker = GeotabDIGAdapter.IServiceTracker<MyGeotabAPIAdapter.Database.Models.DbGdaOServiceTracking>;
using DIGState = GeotabDIGAdapter.State;
using DIGStateMachine = GeotabDIGAdapter.IStateMachine<MyGeotabAPIAdapter.Database.Models.DbGdaMiddlewareVersionInfo>;
using DIGStateReason = GeotabDIGAdapter.StateReason;
using LoopbackMyAdmin = MyGeotabAPIAdapter.Tests.GeotabDIGAdapter.Core.MyAdminAPI.MyAdminAPIHelperDataPathCancellationTests.MyAdminStandIn;
using SingleProvisioningTests = MyGeotabAPIAdapter.Tests.GeotabDIGAdapter.Core.MyAdminAPI.MyAdminAPIHelperSingleProvisioningTests;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Checks that the Geotab DIG Adapter's <see cref="DeviceProvisioningService"/> never hands MyAdmin a device whose
    /// provisioning request may already have reached it. The service marks a claimed record as sent
    /// (ProvisioningRequestSentUtc) immediately before each attempt, and clears the mark when MyAdmin rejects the attempt
    /// before processing it; the claim procedure never claims a marked record, and moves one whose mark is stale to the
    /// fail table. The service runs against a real database, with its real claim procedure, persisters, mappers and unit of
    /// work, and a stand-in for the MyAdmin helper that, like the real one, runs the caller's step before each request it
    /// "sends" (see <see cref="ProvisioningSendHooks"/>); one test uses the real helper against a loopback MyAdmin stand-in.
    /// <para>
    /// Opt-in, as <see cref="DIGDeviceProvisioningServiceStopDatabaseTests"/>: set GEOTABDIGADAPTER_TEST_POSTGRESQL_CONNECTIONSTRING
    /// and/or GEOTABDIGADAPTER_TEST_SQLSERVER_CONNECTIONSTRING to the connection string of a scratch database holding the
    /// current gda schema. Without a connection string, a test is skipped. A test refuses to run if the provisioning queue
    /// holds any record. It adds queue records whose ThirdPartyIds start with a prefix of its own, and deletes every row
    /// carrying that prefix from the queue, its fail table and the provisioned devices afterwards. One test adds a CHECK
    /// constraint to the queue table for the test's prefix, and drops it afterwards.
    /// </para>
    /// </summary>
    [Collection(nameof(DIGOrchestratorStopTestCollection))]
    public class DIGDeviceProvisioningServiceSentStampDatabaseTests
    {
        static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(60);

        // The service's claim-attempt ceiling and stale threshold in these tests (the service's own constant).
        const int MaxClaimAttempts = 5;
        const int StaleThresholdMinutes = 30;

        const string SentReasonStart = "MyAdmin may already have provisioned (and billed) this device: a provisioning request for it was sent at ";

        sealed class QueueRow
        {
            public string ThirdPartyId { get; set; }
            public int ProcessingStatus { get; set; }
            public DateTime? ProcessingStartTimeUtc { get; set; }
            public int RetryCount { get; set; }
            public DateTime? ProvisioningRequestSentUtc { get; set; }
        }

        sealed class FailRow
        {
            public string ThirdPartyId { get; set; }
            public string FailureReason { get; set; }
        }

        /// <summary>
        /// The reason the claim procedure gives a record whose mark is stale.
        /// </summary>
        static string SentReason(DateTime sentUtc, string erpNo, int productId, string thirdPartyId)
        {
            var account = string.IsNullOrEmpty(erpNo) ? "its account (no ErpNo given)" : $"account '{erpNo}'";
            return $"{SentReasonStart}{sentUtc:yyyy-MM-dd HH:mm:ss} UTC and its result was never recorded (the adapter stopped or failed before recording it). Check MyAdmin for a device provisioned to {account} under product {productId} since then before queueing ThirdPartyId '{thirdPartyId}' again.";
        }

        /// <summary>
        /// The provisioning queue records a test adds, and the cleanup of every row carrying their prefix.
        /// </summary>
        sealed class ProvisioningQueue : IAsyncDisposable
        {
            readonly string provider;
            readonly string connectionString;

            ProvisioningQueue(string provider, string connectionString, string prefix, IReadOnlyList<string> thirdPartyIds)
            {
                this.provider = provider;
                this.connectionString = connectionString;
                Prefix = prefix;
                ThirdPartyIds = thirdPartyIds;
            }

            /// <summary>
            /// The prefix of every ThirdPartyId the test adds.
            /// </summary>
            public string Prefix { get; }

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

                var prefix = $"stamptest-{Guid.NewGuid().ToString("N")[..12]}-";
                var thirdPartyIds = Enumerable.Range(1, deviceCount).Select(device => $"{prefix}{device:D4}").ToList();
                var queue = new ProvisioningQueue(provider, connectionString, prefix, thirdPartyIds);

                // A second apart in creation time, so that the service claims them in this order.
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

            public async Task<List<QueueRow>> QueuedAsync()
            {
                using var connection = OpenConnection(provider, connectionString);
                var rows = await connection.QueryAsync<QueueRow>(Sql(provider,
                    @"SELECT ""ThirdPartyId"", CAST(""ProcessingStatus"" AS integer) AS ""ProcessingStatus"", ""ProcessingStartTimeUtc"", CAST(""RetryCount"" AS integer) AS ""RetryCount"", ""ProvisioningRequestSentUtc"" FROM gda.""Q_ProvisionDevices"" WHERE ""ThirdPartyId"" LIKE @Pattern ORDER BY ""ThirdPartyId"";",
                    "SELECT ThirdPartyId, CAST(ProcessingStatus AS int) AS ProcessingStatus, ProcessingStartTimeUtc, CAST(RetryCount AS int) AS RetryCount, ProvisioningRequestSentUtc FROM [gda].[Q_ProvisionDevices] WHERE ThirdPartyId LIKE @Pattern ORDER BY ThirdPartyId;"),
                    new { Pattern = Prefix + "%" });
                return rows.ToList();
            }

            public async Task<QueueRow> QueuedAsync(string thirdPartyId) => (await QueuedAsync()).SingleOrDefault(row => row.ThirdPartyId == thirdPartyId);

            public async Task<List<FailRow>> FailedAsync()
            {
                using var connection = OpenConnection(provider, connectionString);
                var rows = await connection.QueryAsync<FailRow>(Sql(provider,
                    @"SELECT ""ThirdPartyId"", ""FailureReason"" FROM gda.""Q_ProvisionDevicesFail"" WHERE ""ThirdPartyId"" LIKE @Pattern ORDER BY ""ThirdPartyId"";",
                    "SELECT ThirdPartyId, FailureReason FROM [gda].[Q_ProvisionDevicesFail] WHERE ThirdPartyId LIKE @Pattern ORDER BY ThirdPartyId;"),
                    new { Pattern = Prefix + "%" });
                return rows.ToList();
            }

            public async Task<List<(string ThirdPartyId, string GeotabSerialNumber)>> ProvisionedAsync()
            {
                using var connection = OpenConnection(provider, connectionString);
                var rows = await connection.QueryAsync<(string, string)>(Sql(provider,
                    @"SELECT ""ThirdPartyId"", ""GeotabSerialNumber"" FROM gda.""ProvisionedDevices"" WHERE ""ThirdPartyId"" LIKE @Pattern ORDER BY ""ThirdPartyId"";",
                    "SELECT ThirdPartyId, GeotabSerialNumber FROM [gda].[ProvisionedDevices] WHERE ThirdPartyId LIKE @Pattern ORDER BY ThirdPartyId;"),
                    new { Pattern = Prefix + "%" });
                return rows.ToList();
            }

            /// <summary>
            /// Moves a record's claim, and its mark if <paramref name="includeMark"/>, back by the given age.
            /// </summary>
            public async Task BackdateAsync(string thirdPartyId, TimeSpan age, bool includeMark)
            {
                using var connection = OpenConnection(provider, connectionString);
                var affected = await connection.ExecuteAsync(Sql(provider,
                    @"UPDATE gda.""Q_ProvisionDevices"" SET ""ProcessingStartTimeUtc"" = ""ProcessingStartTimeUtc"" - make_interval(secs => @Seconds), ""ProvisioningRequestSentUtc"" = CASE WHEN @IncludeMark THEN ""ProvisioningRequestSentUtc"" - make_interval(secs => @Seconds) ELSE ""ProvisioningRequestSentUtc"" END WHERE ""ThirdPartyId"" = @ThirdPartyId AND ""ProcessingStatus"" = 1;",
                    "UPDATE [gda].[Q_ProvisionDevices] SET ProcessingStartTimeUtc = DATEADD(SECOND, -@Seconds, ProcessingStartTimeUtc), ProvisioningRequestSentUtc = CASE WHEN @IncludeMark = 1 THEN DATEADD(SECOND, -@Seconds, ProvisioningRequestSentUtc) ELSE ProvisioningRequestSentUtc END WHERE ThirdPartyId = @ThirdPartyId AND ProcessingStatus = 1;"),
                    new { ThirdPartyId = thirdPartyId, Seconds = (int)age.TotalSeconds, IncludeMark = includeMark });
                Assert.Equal(1, affected);
            }

            /// <summary>
            /// Sets a record's processing columns and ErpNo as the test needs them.
            /// </summary>
            public async Task SetAsync(string thirdPartyId, int processingStatus, DateTime? claimedAtUtc, int retryCount, DateTime? sentUtc, string erpNo = null)
            {
                using var connection = OpenConnection(provider, connectionString);
                var affected = await connection.ExecuteAsync(Sql(provider,
                    @"UPDATE gda.""Q_ProvisionDevices"" SET ""ProcessingStatus"" = @ProcessingStatus, ""ProcessingStartTimeUtc"" = @ClaimedAtUtc, ""RetryCount"" = @RetryCount, ""ProvisioningRequestSentUtc"" = @SentUtc, ""ErpNo"" = @ErpNo WHERE ""ThirdPartyId"" = @ThirdPartyId;",
                    "UPDATE [gda].[Q_ProvisionDevices] SET ProcessingStatus = @ProcessingStatus, ProcessingStartTimeUtc = @ClaimedAtUtc, RetryCount = @RetryCount, ProvisioningRequestSentUtc = @SentUtc, ErpNo = @ErpNo WHERE ThirdPartyId = @ThirdPartyId;"),
                    new
                    {
                        ThirdPartyId = thirdPartyId,
                        ProcessingStatus = (short)processingStatus,
                        ClaimedAtUtc = claimedAtUtc.HasValue ? DateTime.SpecifyKind(claimedAtUtc.Value, DateTimeKind.Unspecified) : (DateTime?)null,
                        RetryCount = (short)retryCount,
                        SentUtc = sentUtc.HasValue ? DateTime.SpecifyKind(sentUtc.Value, DateTimeKind.Unspecified) : (DateTime?)null,
                        ErpNo = erpNo
                    });
                Assert.Equal(1, affected);
            }

            /// <summary>
            /// Runs the claim procedure as the service does, and returns the records it claimed.
            /// </summary>
            public async Task<List<QueueRow>> ClaimAsync(CancellationToken cancellationToken)
            {
                using var connection = OpenConnection(provider, connectionString);
                var rows = await connection.QueryAsync<QueueRow>(new CommandDefinition(Sql(provider,
                    @"SELECT ""ThirdPartyId"", CAST(""ProcessingStatus"" AS integer) AS ""ProcessingStatus"", ""ProcessingStartTimeUtc"", CAST(""RetryCount"" AS integer) AS ""RetryCount"", ""ProvisioningRequestSentUtc"" FROM gda.""spClaimQProvisionDevicesBatch""(@BatchSize::integer, @StaleThresholdMinutes::integer, @MaxClaimAttempts::integer);",
                    "EXEC [gda].[spClaimQProvisionDevicesBatch] @BatchSize = @BatchSize, @StaleThresholdMinutes = @StaleThresholdMinutes, @MaxClaimAttempts = @MaxClaimAttempts;"),
                    new { BatchSize = 5000, StaleThresholdMinutes, MaxClaimAttempts }, cancellationToken: cancellationToken));
                return rows.ToList();
            }

            /// <summary>
            /// Runs a statement of the test's own against the scratch database.
            /// </summary>
            public async Task ExecuteAsync(string postgreSql, string sqlServer, object parameters = null)
            {
                using var connection = OpenConnection(provider, connectionString);
                await connection.ExecuteAsync(Sql(provider, postgreSql, sqlServer), parameters);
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
                        $@"DELETE FROM {postgreSqlTable} WHERE ""ThirdPartyId"" LIKE @Pattern;",
                        $"DELETE FROM {sqlServerTable} WHERE ThirdPartyId LIKE @Pattern;"),
                        new { Pattern = Prefix + "%" });
                }
            }
        }

        /// <summary>
        /// Stands in for the MyAdmin helper: each provisioning does as <c>behaviour</c> says. <see cref="SendAsync"/> does what
        /// the real helper does before a request: it runs the caller's step, wrapping a failure of it, and then counts the
        /// device as sent.
        /// </summary>
        sealed class HelperStandIn
        {
            public delegate Task<ProvisionDeviceResult> Behaviour(HelperStandIn standIn, DbGdaQProvisionDevice device, CancellationToken cancellationToken, CancellationToken requestCancellationToken, ProvisioningSendHooks sendHooks);

            readonly Behaviour behaviour;

            public HelperStandIn(Behaviour behaviour)
            {
                this.behaviour = behaviour;
                Helper = new Mock<IMyAdminAPIHelper>();
                Helper
                    .Setup(helper => helper.ProvisionDeviceToAccountAsync(It.IsAny<DbGdaQProvisionDevice>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<CancellationToken>(), It.IsAny<ProvisioningSendHooks>()))
                    .Returns((DbGdaQProvisionDevice device, int _, CancellationToken cancellationToken, CancellationToken requestCancellationToken, ProvisioningSendHooks sendHooks) =>
                    {
                        Called.Enqueue(device.ThirdPartyId);
                        return this.behaviour(this, device, cancellationToken, requestCancellationToken, sendHooks);
                    });
            }

            public Mock<IMyAdminAPIHelper> Helper { get; }

            /// <summary>The ThirdPartyId of every device the service asked to provision.</summary>
            public ConcurrentQueue<string> Called { get; } = new();

            /// <summary>The ThirdPartyId of every device "sent" to MyAdmin: its caller's step succeeded.</summary>
            public ConcurrentQueue<string> Sent { get; } = new();

            public TaskCompletionSource FirstSent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            /// <summary>
            /// As the real helper before each request: no request once the caller's token is cancelled, then the caller's step,
            /// whose failure comes out wrapped and whose cancellation by the caller's token comes out as it is.
            /// </summary>
            public async Task SendAsync(DbGdaQProvisionDevice device, CancellationToken cancellationToken, ProvisioningSendHooks sendHooks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Assert.NotNull(sendHooks);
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
                Sent.Enqueue(device.ThirdPartyId);
                FirstSent.TrySetResult();
            }
        }

        static ProvisionDeviceResult Success(DbGdaQProvisionDevice device) => new() { IsSuccess = true, GeotabSerialNumber = "G9" + device.ThirdPartyId[^4..] };

        /// <summary>
        /// Wraps an awaiter, recording each interval wait the service asks for. A wait longer than 30 seconds is a pause.
        /// </summary>
        sealed class RecordingAwaiter : DIGAwaiter
        {
            readonly DIGAwaiter inner;

            public RecordingAwaiter(DIGAwaiter inner) => this.inner = inner;

            public TaskCompletionSource<TimeSpan> PauseStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource ThrottleWaitStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public bool ServiceIsPausedForDatabaseMaintenance => inner.ServiceIsPausedForDatabaseMaintenance;
            public string ServiceName => inner.ServiceName;

            public Task WaitForConfiguredIntervalAsync(TimeSpan delayTimeSpan, DIGDelayIntervalType intervalType, CancellationToken cancellationToken)
            {
                if (delayTimeSpan > TimeSpan.FromSeconds(30))
                {
                    PauseStarted.TrySetResult(delayTimeSpan);
                }
                else
                {
                    ThrottleWaitStarted.TrySetResult();
                }
                return inner.WaitForConfiguredIntervalAsync(delayTimeSpan, intervalType, cancellationToken);
            }

            public Task<bool> WaitForConnectivityRestorationIfNeededAsync(CancellationToken cancellationToken) => inner.WaitForConnectivityRestorationIfNeededAsync(cancellationToken);
            public Task WaitForDatabaseMaintenanceCompletionIfNeededAsync(CancellationToken cancellationToken) => inner.WaitForDatabaseMaintenanceCompletionIfNeededAsync(cancellationToken);
            public Task WaitForPrerequisiteServicesIfNeededAsync(List<DIGAdapterService> prerequisiteServices, CancellationToken cancellationToken) => inner.WaitForPrerequisiteServicesIfNeededAsync(prerequisiteServices, cancellationToken);
            public Task WaitForPrerequisiteServiceToProcessEntitiesAsync(DIGAdapterService prerequisiteService, CancellationToken cancellationToken) => inner.WaitForPrerequisiteServiceToProcessEntitiesAsync(prerequisiteService, cancellationToken);
            public Task<TResult> WaitForMyAdminCallAsync<TResult>(Func<Task<TResult>> call, CancellationToken cancellationToken, bool holdAfterFailure = false) => inner.WaitForMyAdminCallAsync(call, cancellationToken, holdAfterFailure);
            public Task<TResult> WaitForDIGCallAsync<TResult>(Func<Task<TResult>> call, CancellationToken cancellationToken, bool holdAfterFailure = false) => inner.WaitForDIGCallAsync(call, cancellationToken, holdAfterFailure);
            public Task WriteDuringMyAdminCallAsync(Func<Task> write, CancellationToken cancellationToken, bool writeIfStopped = false) => inner.WriteDuringMyAdminCallAsync(write, cancellationToken, writeIfStopped);
        }

        /// <summary>
        /// An awaiter with no prerequisite services and no database maintenance to wait for, whose interval wait is a plain
        /// delay. The service is internal, so Moq can't stand in for an awaiter of it.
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
        /// A state machine with no active state reason, which records the exceptions the service hands it.
        /// </summary>
        sealed class TestStateMachine : DIGStateMachine
        {
            public DIGState CurrentState => DIGState.Normal;
            public string Id => "test";
            public ConcurrentQueue<Exception> HandledExceptions { get; } = new();
            public Action<Exception> OnHandleException { get; init; }
            public IReadOnlyCollection<DIGStateReason> GetActiveStateReasons() => Array.Empty<DIGStateReason>();
            public string GetServicesNotYetPausedForDbMaintenance() => string.Empty;
            public string GetServicesNotYetRegistered() => string.Empty;
            public IReadOnlyDictionary<string, bool> GetServicePauseStatuses() => new Dictionary<string, bool>();
            public void HandleException(Exception exception, NLogLogLevelName logLevel)
            {
                HandledExceptions.Enqueue(exception);
                OnHandleException?.Invoke(exception);
            }
            public Task<bool> IsAdapterDatabaseAccessibleAsync(IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context) => Task.FromResult(true);
            public bool IsStateReasonActive(DIGStateReason stateReason) => false;
            public void RegisterService(string serviceName, bool participateInDatabaseMaintenancePauses) { }
            public void SetStateReason(DIGStateReason stateReason, bool isActive) { }
            public void UpdateServicePauseStatus(string serviceName, bool isPaused) { }
        }

        /// <summary>
        /// A provisioned devices persister whose every write fails as a write that kept timing out until the transaction
        /// policy stopped retrying does (<see cref="DatabaseResilienceHelper.IsFailureAfterTimeoutRetriesExhausted"/>), or, with
        /// the lost connection mark, as one that kept losing its connection does
        /// (<see cref="DatabaseResilienceHelper.IsFailureAfterLostConnectionRetriesExhausted"/>).
        /// </summary>
        sealed class TimingOutProvisionedDevicePersister(string retriesExhaustedDataKey = DatabaseResilienceHelper.TimeoutRetriesExhaustedDataKey) : IGenericEntityPersister<DbGdaProvisionedDevice>
        {
            public const string FailureMessage = "Simulated database failure: the write could not be completed.";

            public Task PersistEntitiesToDatabaseAsync(IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> adapterContext, IEnumerable<DbGdaProvisionedDevice> entitiesToPersist, CancellationTokenSource cancellationTokenSource, global::MyGeotabAPIAdapter.Logging.LogLevel logLevel, bool logPersistenceOperationDetails = true, bool useStandaloneDbConnection = false)
            {
                return Task.FromException(TimeoutRetriesExhausted(FailureMessage, retriesExhaustedDataKey));
            }
        }

        /// <summary>
        /// Writes to the fail table fail as a write does once the transaction policy's timeout retries are exhausted.
        /// </summary>
        sealed class TimingOutFailedDevicePersister : IGenericEntityPersister<DbGdaQProvisionDeviceFail>
        {
            public Task PersistEntitiesToDatabaseAsync(IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> adapterContext, IEnumerable<DbGdaQProvisionDeviceFail> entitiesToPersist, CancellationTokenSource cancellationTokenSource, global::MyGeotabAPIAdapter.Logging.LogLevel logLevel, bool logPersistenceOperationDetails = true, bool useStandaloneDbConnection = false)
            {
                return Task.FromException(TimeoutRetriesExhausted(TimingOutProvisionedDevicePersister.FailureMessage));
            }
        }

        static Exception TimeoutRetriesExhausted(string message, string retriesExhaustedDataKey = DatabaseResilienceHelper.TimeoutRetriesExhaustedDataKey)
        {
            var exception = new InvalidOperationException(message);
            exception.Data[retriesExhaustedDataKey] = true;
            return exception;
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
        /// Creates the service as the adapter's dependency injection does, with the real database pieces, the given MyAdmin
        /// helper, awaiter and state machine, and a service tracker that records nothing. A test may give the provisioned
        /// devices' persister in place of the real one.
        /// </summary>
        static DeviceProvisioningService CreateService(string provider, string connectionString, IMyAdminAPIHelper myAdminAPIHelper, AdapterStopTokens adapterStopTokens, DIGAwaiter awaiter, DIGStateMachine stateMachine,
            IGenericEntityPersister<DbGdaProvisionedDevice> provisionedDevicePersister = null, IGenericEntityPersister<DbGdaQProvisionDeviceFail> failedDevicePersister = null)
        {
            var configuration = new Mock<IDIGAdapterConfiguration>();
            configuration.Setup(adapterConfiguration => adapterConfiguration.TimeoutSecondsForDIGTasks).Returns(30);
            configuration.Setup(adapterConfiguration => adapterConfiguration.DeviceProvisioningServiceMaxClaimAttempts).Returns(MaxClaimAttempts);

            var serviceTracker = new Mock<DIGServiceTracker>();
            serviceTracker
                .Setup(tracker => tracker.UpdateDbOServiceTrackingRecordAsync(It.IsAny<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>(), It.IsAny<DIGAdapterService>(),
                    It.IsAny<DateTime?>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);

            return new DeviceProvisioningService(configuration.Object, adapterStopTokens, new DIGAdapterDatabaseObjectNames(), Mock.Of<DIGAdapterEnvironment>(),
                awaiter, new ExceptionHelper(), myAdminAPIHelper, serviceTracker.Object, stateMachine, CreateContext(provider, connectionString),
                new GenericEntityPersister<DbGdaQProvisionDevice>(new EntityPersistenceLogger()),
                failedDevicePersister ?? new GenericEntityPersister<DbGdaQProvisionDeviceFail>(new EntityPersistenceLogger()),
                provisionedDevicePersister ?? new GenericEntityPersister<DbGdaProvisionedDevice>(new EntityPersistenceLogger()),
                new DbGdaQProvisionDeviceDbGdaProvisionedDeviceEntityMapper(),
                new DbGdaQProvisionDeviceDbGdaQProvisionDeviceFailEntityMapper());
        }

        static DeviceProvisioningService CreateService(string provider, string connectionString, HelperStandIn myAdmin, AdapterStopTokens adapterStopTokens, DIGStateMachine stateMachine = null, DIGAwaiter awaiter = null,
            IGenericEntityPersister<DbGdaProvisionedDevice> provisionedDevicePersister = null, IGenericEntityPersister<DbGdaQProvisionDeviceFail> failedDevicePersister = null)
        {
            return CreateService(provider, connectionString, myAdmin.Helper.Object, adapterStopTokens, awaiter ?? new RecordingAwaiter(new NoPrerequisiteAwaiter()), stateMachine ?? new TestStateMachine(), provisionedDevicePersister, failedDevicePersister);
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
        /// Waits for the service's run to end, within <paramref name="limit"/>, and returns how it ended.
        /// </summary>
        static async Task<Exception> WaitForTheEndAsync(Task run, TimeSpan limit, CancellationToken testCancellationToken)
        {
            var exception = await Record.ExceptionAsync(() => run.WaitAsync(limit, testCancellationToken));
            Assert.True(run.IsCompleted, $"The service did not end within {limit.TotalSeconds:0} seconds.");
            return exception;
        }

        /// <summary>
        /// Signals the adapter's stop and checks that the service ends cancelled within <paramref name="limit"/>.
        /// </summary>
        static async Task StopAndAssertEndsCanceledAsync(Task run, AdapterStopTokens adapterStopTokens, TimeSpan limit)
        {
            adapterStopTokens.SignalStop();
            var exception = await Record.ExceptionAsync(() => run.WaitAsync(limit, TestContext.Current.CancellationToken));
            Assert.True(run.IsCompleted, $"The service did not end within {limit.TotalSeconds:0} seconds of the stop.");
            Assert.True(exception is OperationCanceledException, $"The service did not end cancelled within {limit.TotalSeconds:0} seconds of the stop: {exception?.GetType().Name ?? "it ended without an exception"}.");
        }

        static void AssertReleasedUnmarked(QueueRow row)
        {
            Assert.True(row.ProcessingStatus == 0 && row.ProcessingStartTimeUtc == null && row.ProvisioningRequestSentUtc == null,
                $"The record '{row.ThirdPartyId}' is not released unmarked: ProcessingStatus {row.ProcessingStatus}, ProcessingStartTimeUtc {row.ProcessingStartTimeUtc:O}, ProvisioningRequestSentUtc {row.ProvisioningRequestSentUtc:O}.");
        }

        /// <summary>
        /// Checks that a kept record is still claimed, marked as sent no earlier than its claim.
        /// </summary>
        static void AssertKeptAndMarked(QueueRow row)
        {
            Assert.NotNull(row);
            Assert.Equal(1, row.ProcessingStatus);
            Assert.NotNull(row.ProcessingStartTimeUtc);
            Assert.True(row.ProvisioningRequestSentUtc.HasValue, $"The record '{row.ThirdPartyId}' is not marked as sent.");
            Assert.True(row.ProvisioningRequestSentUtc.Value >= row.ProcessingStartTimeUtc.Value,
                $"The record '{row.ThirdPartyId}' was marked as sent at {row.ProvisioningRequestSentUtc:O}, before its claim at {row.ProcessingStartTimeUtc:O}.");
        }

        /// <summary>
        /// Runs a fresh service, with a stand-in that provisions every device at once, until it has sent a device or the
        /// queue holds none of the test's records, then stops it. Returns the stand-in.
        /// </summary>
        static async Task<HelperStandIn> RunAFreshAdapterAsync(string provider, string connectionString, ProvisioningQueue queue)
        {
            var myAdmin = new HelperStandIn(async (standIn, device, cancellationToken, _, sendHooks) =>
            {
                await standIn.SendAsync(device, cancellationToken, sendHooks);
                return Success(device);
            });
            using var adapterStopTokens = new AdapterStopTokens();
            var run = RunAsync(CreateService(provider, connectionString, myAdmin, adapterStopTokens), CancellationToken.None);
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
            while (DateTime.UtcNow < deadline && myAdmin.Called.IsEmpty && (await queue.QueuedAsync()).Count > 0)
            {
                await Task.Delay(250, TestContext.Current.CancellationToken);
            }
            await StopAndAssertEndsAsync(run, adapterStopTokens, TimeSpan.FromSeconds(15));
            return myAdmin;
        }

        /// <summary>
        /// Signals the adapter's stop and checks that the service ends within <paramref name="limit"/>: cancelled, or, if the
        /// stop came between two passes of its loop, without an exception.
        /// </summary>
        static async Task StopAndAssertEndsAsync(Task run, AdapterStopTokens adapterStopTokens, TimeSpan limit)
        {
            adapterStopTokens.SignalStop();
            var exception = await Record.ExceptionAsync(() => run.WaitAsync(limit, TestContext.Current.CancellationToken));
            Assert.True(run.IsCompleted, $"The service did not end within {limit.TotalSeconds:0} seconds of the stop.");
            Assert.True(exception is null or OperationCanceledException, $"The service ended with {exception?.GetType().Name}: {exception?.Message}");
        }

        /// <summary>
        /// The defect, case (a): a provisioning still under way in MyAdmin when the stop's grace period ends keeps its queue
        /// record, marked as sent. Once the mark (and the claim) are stale, a fresh adapter must not hand the device to MyAdmin
        /// again, because MyAdmin may already have provisioned, and billed, it: the claim procedure moves the record to the
        /// fail table instead, with the time of the mark. Before the fix, the fresh adapter provisioned it again.
        /// </summary>
        [Theory(Timeout = 180000)]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task ARequestCutByTheGracePeriod_IsNotSentAgain_WhenItsClaimGoesStale_AndMovesToTheFailTable(string provider)
        {
            var connectionString = DigConnectionStringOrSkip(provider);
            await using var queue = await ProvisioningQueue.CreateAsync(provider, connectionString, deviceCount: 1);
            var device = queue.ThirdPartyIds[0];

            // First run: the request is on the wire when the grace period ends.
            var firstMyAdmin = new HelperStandIn(async (standIn, queuedDevice, cancellationToken, requestCancellationToken, sendHooks) =>
            {
                await standIn.SendAsync(queuedDevice, cancellationToken, sendHooks);
                await Task.Delay(Timeout.Infinite, requestCancellationToken);
                throw new InvalidOperationException("Unreachable.");
            });
            using (var firstStopTokens = new AdapterStopTokens())
            using (var logCapture = new DIGStopLogCapture("*"))
            {
                var firstRun = RunAsync(CreateService(provider, connectionString, firstMyAdmin, firstStopTokens), CancellationToken.None);
                await firstMyAdmin.FirstSent.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);
                await StopAndAssertEndsCanceledAsync(firstRun, firstStopTokens, WaitTimeout);
                Assert.Contains(logCapture.Events, logEvent => logEvent.StartsWith("Warn|") && logEvent.Contains(device) && logEvent.Contains("grace period ended") && logEvent.Contains("marked as sent"));
            }
            Assert.Equal([device], firstMyAdmin.Sent);
            var kept = await queue.QueuedAsync(device);
            AssertKeptAndMarked(kept);

            // The claim and the mark go stale.
            await queue.BackdateAsync(device, TimeSpan.FromMinutes(31), includeMark: true);
            var markedAtUtc = (await queue.QueuedAsync(device)).ProvisioningRequestSentUtc.Value;

            // Second run: a fresh adapter claims again.
            var secondMyAdmin = await RunAFreshAdapterAsync(provider, connectionString, queue);

            Assert.True(secondMyAdmin.Called.IsEmpty, $"The device '{device}' was handed to MyAdmin again after its claim went stale ({secondMyAdmin.Called.Count} call(s)): MyAdmin may already have provisioned it.");
            Assert.Empty(await queue.QueuedAsync());
            var failed = Assert.Single(await queue.FailedAsync());
            Assert.Equal(device, failed.ThirdPartyId);
            Assert.Equal(SentReason(markedAtUtc, null, 1, device), failed.FailureReason);
            Assert.Empty(await queue.ProvisionedAsync());
        }

        /// <summary>
        /// Case (c): MyAdmin provisioned the device, but its result could not be written even after the timeout retries,
        /// so the service stops with the record kept, marked as sent. Once the mark is stale, a fresh adapter does not send it
        /// again: it moves to the fail table.
        /// </summary>
        [Theory(Timeout = 180000)]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task AResultThatCannotBeWritten_KeepsTheRecordMarked_AndItIsNotSentAgain(string provider)
        {
            var connectionString = DigConnectionStringOrSkip(provider);
            await using var queue = await ProvisioningQueue.CreateAsync(provider, connectionString, deviceCount: 1);
            var device = queue.ThirdPartyIds[0];

            ProvisionDeviceResult provisioned = null;
            var firstMyAdmin = new HelperStandIn(async (standIn, queuedDevice, cancellationToken, _, sendHooks) =>
            {
                await standIn.SendAsync(queuedDevice, cancellationToken, sendHooks);
                return provisioned = Success(queuedDevice);
            });
            using (var firstStopTokens = new AdapterStopTokens())
            using (var logCapture = new DIGStopLogCapture("*"))
            {
                // The service rethrows the failure, and the main loop hands it to the state machine: stop then.
                var stateMachine = new TestStateMachine { OnHandleException = _ => firstStopTokens.SignalStop() };
                var firstRun = RunAsync(CreateService(provider, connectionString, firstMyAdmin, firstStopTokens, stateMachine, provisionedDevicePersister: new TimingOutProvisionedDevicePersister()), CancellationToken.None);
                await WaitForTheEndAsync(firstRun, WaitTimeout, TestContext.Current.CancellationToken);

                // The error names the serial number MyAdmin gave the device, so that it can be recorded without searching MyAdmin for it.
                Assert.Contains(logCapture.Events, logEvent => logEvent.StartsWith("Error|") && logEvent.Contains($"while recording the result of provisioning device '{device}'") && logEvent.Contains("marked as sent")
                    && logEvent.Contains($"Record serial number '{provisioned.GeotabSerialNumber}' for it in "));
                Assert.True(DatabaseResilienceHelper.IsFailureAfterTimeoutRetriesExhausted(Assert.Single(stateMachine.HandledExceptions)));
            }
            Assert.Equal([device], firstMyAdmin.Sent);
            AssertKeptAndMarked(await queue.QueuedAsync(device));
            Assert.Empty(await queue.FailedAsync());

            await queue.BackdateAsync(device, TimeSpan.FromMinutes(31), includeMark: true);
            var markedAtUtc = (await queue.QueuedAsync(device)).ProvisioningRequestSentUtc.Value;

            var secondMyAdmin = await RunAFreshAdapterAsync(provider, connectionString, queue);

            Assert.True(secondMyAdmin.Called.IsEmpty, $"The device '{device}' was handed to MyAdmin again ({secondMyAdmin.Called.Count} call(s)).");
            Assert.Empty(await queue.QueuedAsync());
            Assert.Equal(SentReason(markedAtUtc, null, 1, device), Assert.Single(await queue.FailedAsync()).FailureReason);
        }

        /// <summary>
        /// Case (c) again, with a result whose write kept losing its connection until the transaction policy stopped retrying
        /// (<see cref="DatabaseResilienceHelper.IsFailureAfterLostConnectionRetriesExhausted"/>), instead of timing out. It is
        /// handled the same way: the failure is rethrown, so the service stops, with the record kept and marked as sent, and the
        /// device is not recorded as failed.
        /// </summary>
        [Theory(Timeout = 180000)]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task AResultThatCannotBeWrittenAfterTheLostConnectionRetries_KeepsTheRecordMarked_AndStopsTheService(string provider)
        {
            var connectionString = DigConnectionStringOrSkip(provider);
            await using var queue = await ProvisioningQueue.CreateAsync(provider, connectionString, deviceCount: 1);
            var device = queue.ThirdPartyIds[0];

            ProvisionDeviceResult provisioned = null;
            var myAdmin = new HelperStandIn(async (standIn, queuedDevice, cancellationToken, _, sendHooks) =>
            {
                await standIn.SendAsync(queuedDevice, cancellationToken, sendHooks);
                return provisioned = Success(queuedDevice);
            });
            using var stopTokens = new AdapterStopTokens();
            using var logCapture = new DIGStopLogCapture("*");
            var stateMachine = new TestStateMachine { OnHandleException = _ => stopTokens.SignalStop() };
            var run = RunAsync(CreateService(provider, connectionString, myAdmin, stopTokens, stateMachine, provisionedDevicePersister: new TimingOutProvisionedDevicePersister(DatabaseResilienceHelper.LostConnectionRetriesExhaustedDataKey)), CancellationToken.None);
            await WaitForTheEndAsync(run, WaitTimeout, TestContext.Current.CancellationToken);

            Assert.Contains(logCapture.Events, logEvent => logEvent.StartsWith("Error|") && logEvent.Contains($"while recording the result of provisioning device '{device}'") && logEvent.Contains("marked as sent")
                && logEvent.Contains($"Record serial number '{provisioned.GeotabSerialNumber}' for it in "));
            var handled = Assert.Single(stateMachine.HandledExceptions);
            Assert.True(DatabaseResilienceHelper.IsFailureAfterLostConnectionRetriesExhausted(handled));
            Assert.Equal([device], myAdmin.Sent);
            AssertKeptAndMarked(await queue.QueuedAsync(device));
            Assert.Empty(await queue.FailedAsync());
        }

        /// <summary>
        /// Case (c) with a failure result that leaves open whether MyAdmin provisioned the device, and that carries the serial
        /// number of the device MyAdmin created before the failure: the failure can't be written even after the timeout retries.
        /// The service stops with the record kept and marked as sent, as for a success, and the error names the serial number,
        /// which only the log holds.
        /// </summary>
        [Theory(Timeout = 180000)]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task AFailureThatMayHaveProvisionedAndCannotBeWritten_NamesTheSerialNumber_AndStopsTheService(string provider)
        {
            var connectionString = DigConnectionStringOrSkip(provider);
            await using var queue = await ProvisioningQueue.CreateAsync(provider, connectionString, deviceCount: 1);
            var device = queue.ThirdPartyIds[0];
            var serialNumber = "G9" + device[^4..];

            var myAdmin = new HelperStandIn(async (standIn, queuedDevice, cancellationToken, _, sendHooks) =>
            {
                await standIn.SendAsync(queuedDevice, cancellationToken, sendHooks);
                return new ProvisionDeviceResult
                {
                    IsSuccess = false,
                    MayHaveBeenProvisioned = true,
                    GeotabSerialNumber = serialNumber,
                    ErrorSource = ErrorSource.MyAdminAPI,
                    ErrorMessage = $"{ProvisionDeviceResult.MayHaveBeenProvisionedPhrase}: MyAdmin answered with a failed result."
                };
            });
            using var stopTokens = new AdapterStopTokens();
            using var logCapture = new DIGStopLogCapture("*");
            var stateMachine = new TestStateMachine { OnHandleException = _ => stopTokens.SignalStop() };
            var run = RunAsync(CreateService(provider, connectionString, myAdmin, stopTokens, stateMachine, failedDevicePersister: new TimingOutFailedDevicePersister()), CancellationToken.None);
            await WaitForTheEndAsync(run, WaitTimeout, TestContext.Current.CancellationToken);

            Assert.Contains(logCapture.Events, logEvent => logEvent.StartsWith("Error|") && logEvent.Contains($"while recording the result of provisioning device '{device}'") && logEvent.Contains("marked as sent")
                && logEvent.Contains($"Check MyAdmin for the device with serial number '{serialNumber}'"));
            Assert.True(DatabaseResilienceHelper.IsFailureAfterTimeoutRetriesExhausted(Assert.Single(stateMachine.HandledExceptions)));
            Assert.Equal([device], myAdmin.Sent);
            AssertKeptAndMarked(await queue.QueuedAsync(device));
            Assert.Empty(await queue.FailedAsync());
        }

        /// <summary>
        /// The claim procedure on its own. A record marked as sent 29 minutes ago is neither claimed nor failed, even with a
        /// stale claim, and even at the claim ceiling, where the exhausted-row sweep would otherwise take it. One marked 31
        /// minutes ago is failed with the reason that MyAdmin may already have provisioned it, whatever its ErpNo, and is not
        /// returned. Unmarked records behave as before: a stale one is reclaimed with one more claim attempt, and an exhausted
        /// one is swept.
        /// </summary>
        [Theory(Timeout = 60000)]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task TheClaimProcedure_NeverClaimsAMarkedRecord_FailsOneWhoseMarkIsStale_AndLeavesUnmarkedRecordsAsBefore(string provider)
        {
            var connectionString = DigConnectionStringOrSkip(provider);
            await using var queue = await ProvisioningQueue.CreateAsync(provider, connectionString, deviceCount: 7);
            var ids = queue.ThirdPartyIds;
            var nowUtc = DateTime.UtcNow;
            var staleClaimUtc = nowUtc.AddMinutes(-40);
            await queue.SetAsync(ids[0], 1, staleClaimUtc, 0, nowUtc.AddMinutes(-29));
            await queue.SetAsync(ids[1], 1, staleClaimUtc, MaxClaimAttempts, nowUtc.AddMinutes(-29));
            await queue.SetAsync(ids[2], 1, staleClaimUtc, 0, nowUtc.AddMinutes(-31), erpNo: null);
            await queue.SetAsync(ids[3], 1, staleClaimUtc, 0, nowUtc.AddMinutes(-31), erpNo: "ERP-S3");
            await queue.SetAsync(ids[4], 1, staleClaimUtc, 0, nowUtc.AddMinutes(-31), erpNo: "");
            await queue.SetAsync(ids[5], 1, staleClaimUtc, 1, null);
            await queue.SetAsync(ids[6], 0, null, MaxClaimAttempts, null);
            var before = (await queue.QueuedAsync()).ToDictionary(row => row.ThirdPartyId);

            var claimed = await queue.ClaimAsync(TestContext.Current.CancellationToken);

            var reclaimed = Assert.Single(claimed);
            Assert.Equal(ids[5], reclaimed.ThirdPartyId);
            Assert.Equal(1, reclaimed.ProcessingStatus);
            Assert.Equal(2, reclaimed.RetryCount);
            Assert.Null(reclaimed.ProvisioningRequestSentUtc);

            var queued = await queue.QueuedAsync();
            Assert.Equal([ids[0], ids[1], ids[5]], queued.Select(row => row.ThirdPartyId));
            foreach (var untouched in queued.Take(2))
            {
                var original = before[untouched.ThirdPartyId];
                Assert.Equal(original.ProcessingStatus, untouched.ProcessingStatus);
                Assert.Equal(original.ProcessingStartTimeUtc, untouched.ProcessingStartTimeUtc);
                Assert.Equal(original.RetryCount, untouched.RetryCount);
                Assert.Equal(original.ProvisioningRequestSentUtc, untouched.ProvisioningRequestSentUtc);
            }

            var failed = (await queue.FailedAsync()).ToDictionary(row => row.ThirdPartyId, row => row.FailureReason);
            Assert.Equal([ids[2], ids[3], ids[4], ids[6]], failed.Keys.OrderBy(id => id, StringComparer.Ordinal));
            Assert.Equal(SentReason(before[ids[2]].ProvisioningRequestSentUtc.Value, null, 1, ids[2]), failed[ids[2]]);
            Assert.Equal(SentReason(before[ids[3]].ProvisioningRequestSentUtc.Value, "ERP-S3", 1, ids[3]), failed[ids[3]]);
            Assert.Equal(SentReason(before[ids[4]].ProvisioningRequestSentUtc.Value, "", 1, ids[4]), failed[ids[4]]);
            Assert.Equal($"Exceeded {MaxClaimAttempts} claim attempts.", failed[ids[6]]);
        }

        /// <summary>
        /// A record marked as sent whose ProcessingStatus is 0, as an operator may leave it, is moved to the fail table once
        /// its mark is stale, and is not claimed.
        /// </summary>
        [Theory(Timeout = 60000)]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task TheClaimProcedure_FailsAnAvailableRecordWhoseMarkIsStale(string provider)
        {
            var connectionString = DigConnectionStringOrSkip(provider);
            await using var queue = await ProvisioningQueue.CreateAsync(provider, connectionString, deviceCount: 1);
            var device = queue.ThirdPartyIds[0];
            await queue.SetAsync(device, 0, null, 0, DateTime.UtcNow.AddMinutes(-31));
            var markedAtUtc = (await queue.QueuedAsync(device)).ProvisioningRequestSentUtc.Value;

            var claimed = await queue.ClaimAsync(TestContext.Current.CancellationToken);

            Assert.Empty(claimed);
            Assert.Empty(await queue.QueuedAsync());
            Assert.Equal(SentReason(markedAtUtc, null, 1, device), Assert.Single(await queue.FailedAsync()).FailureReason);
        }

        /// <summary>
        /// Case (e)'s fence: before the first of two devices is sent, another claim takes its record back (a claim stamp of its
        /// own), as another instance's would once this claim is stale. The mark matches no row, so the device is not sent, and
        /// nothing is written or released for it: its record stays as the other claim left it. The second device is provisioned
        /// as usual, and one warning counts the device left to the other claim.
        /// </summary>
        [Theory(Timeout = 120000)]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task ARecordTakenBackByAnotherClaimBeforeItIsSent_IsNotSent_AndIsLeftToThatClaim(string provider)
        {
            var connectionString = DigConnectionStringOrSkip(provider);
            await using var queue = await ProvisioningQueue.CreateAsync(provider, connectionString, deviceCount: 2);
            var ids = queue.ThirdPartyIds;
            var otherClaimUtc = DateTime.UtcNow.AddSeconds(30);
            var myAdmin = new HelperStandIn(async (standIn, device, cancellationToken, _, sendHooks) =>
            {
                if (device.ThirdPartyId == ids[0])
                {
                    await queue.SetAsync(ids[0], 1, otherClaimUtc, 1, null);
                }
                await standIn.SendAsync(device, cancellationToken, sendHooks);
                return Success(device);
            });
            using var adapterStopTokens = new AdapterStopTokens();
            var awaiter = new RecordingAwaiter(new NoPrerequisiteAwaiter());
            var stateMachine = new TestStateMachine();
            using var logCapture = new DIGStopLogCapture("*");

            var run = RunAsync(CreateService(provider, connectionString, myAdmin, adapterStopTokens, stateMachine, awaiter), CancellationToken.None);
            // The batch, then an empty claim (the other claim's record isn't stale), then the usual wait.
            await awaiter.ThrottleWaitStarted.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);
            await StopAndAssertEndsAsync(run, adapterStopTokens, TimeSpan.FromSeconds(15));

            Assert.Equal(ids, myAdmin.Called);
            Assert.Equal([ids[1]], myAdmin.Sent);
            var left = Assert.Single(await queue.QueuedAsync());
            Assert.Equal(ids[0], left.ThirdPartyId);
            Assert.Equal(1, left.ProcessingStatus);
            Assert.Equal(1, left.RetryCount);
            Assert.True(left.ProcessingStartTimeUtc > DateTime.UtcNow, $"The other claim's stamp was changed: {left.ProcessingStartTimeUtc:O}.");
            Assert.Null(left.ProvisioningRequestSentUtc);
            Assert.Equal([(ids[1], "G9" + ids[1][^4..])], await queue.ProvisionedAsync());
            Assert.Empty(await queue.FailedAsync());
            Assert.Single(logCapture.Events, logEvent => logEvent == "Warn|1 claimed devices were taken back by another claim before they were sent, and were left to it.");
            Assert.Empty(stateMachine.HandledExceptions);
            Assert.DoesNotContain(logCapture.Events, logEvent => logEvent.StartsWith("Error|") || logEvent.StartsWith("Fatal|"));
        }

        /// <summary>
        /// MyAdmin answered that the session had expired and the login to renew it failed, after the record was marked as
        /// sent: the helper throws a <see cref="MyAdminConnectionException"/>, MyAdmin processed nothing, and the release clears
        /// the mark, so the record is claimable at once.
        /// </summary>
        [Theory(Timeout = 120000)]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task AFailedReLoginAfterTheRecordWasMarked_ReleasesItUnmarked_AndItIsClaimableAtOnce(string provider)
        {
            var connectionString = DigConnectionStringOrSkip(provider);
            await using var queue = await ProvisioningQueue.CreateAsync(provider, connectionString, deviceCount: 1);
            var device = queue.ThirdPartyIds[0];
            DateTime? markWhileSending = null;
            var myAdmin = new HelperStandIn(async (standIn, queuedDevice, cancellationToken, _, sendHooks) =>
            {
                await standIn.SendAsync(queuedDevice, cancellationToken, sendHooks);
                markWhileSending = (await queue.QueuedAsync(queuedDevice.ThirdPartyId)).ProvisioningRequestSentUtc;
                throw new MyAdminConnectionException("re-login failed");
            });
            using var adapterStopTokens = new AdapterStopTokens();
            var stateMachine = new TestStateMachine { OnHandleException = _ => adapterStopTokens.SignalStop() };

            var run = RunAsync(CreateService(provider, connectionString, myAdmin, adapterStopTokens, stateMachine), CancellationToken.None);
            await WaitForTheEndAsync(run, WaitTimeout, TestContext.Current.CancellationToken);

            Assert.NotNull(markWhileSending);
            Assert.IsType<MyAdminConnectionException>(Assert.Single(stateMachine.HandledExceptions));
            AssertReleasedUnmarked(Assert.Single(await queue.QueuedAsync()));
            var claimed = Assert.Single(await queue.ClaimAsync(TestContext.Current.CancellationToken));
            Assert.Equal(device, claimed.ThirdPartyId);
            Assert.Equal(0, claimed.RetryCount);
            Assert.Empty(await queue.FailedAsync());
        }

        /// <summary>
        /// Fail closed: the adapter database refuses to mark the record as sent (a CHECK constraint the test adds, which allows
        /// the release's NULL). The request is not sent, the device and the unattempted records are released unmarked, the
        /// database's failure goes to the state machine, and nothing says the device may have been provisioned.
        /// </summary>
        [Theory(Timeout = 120000)]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task AMarkThatCannotBeWritten_SendsNothing_ReleasesTheBatch_AndHandsTheFailureToTheStateMachine(string provider)
        {
            var connectionString = DigConnectionStringOrSkip(provider);
            await using var queue = await ProvisioningQueue.CreateAsync(provider, connectionString, deviceCount: 3);
            var ids = queue.ThirdPartyIds;
            var constraintName = $"CK_Q_ProvisionDevices_SentStampTest_{Guid.NewGuid():N}"[..60];
            await queue.ExecuteAsync(
                $@"ALTER TABLE gda.""Q_ProvisionDevices"" ADD CONSTRAINT ""{constraintName}"" CHECK (""ProvisioningRequestSentUtc"" IS NULL OR ""ThirdPartyId"" NOT LIKE '{queue.Prefix}%') NOT VALID;",
                $"ALTER TABLE [gda].[Q_ProvisionDevices] WITH NOCHECK ADD CONSTRAINT [{constraintName}] CHECK ([ProvisioningRequestSentUtc] IS NULL OR [ThirdPartyId] NOT LIKE '{queue.Prefix}%');");
            try
            {
                var myAdmin = new HelperStandIn(async (standIn, device, cancellationToken, _, sendHooks) =>
                {
                    await standIn.SendAsync(device, cancellationToken, sendHooks);
                    return Success(device);
                });
                using var adapterStopTokens = new AdapterStopTokens();
                var stateMachine = new TestStateMachine { OnHandleException = _ => adapterStopTokens.SignalStop() };
                using var logCapture = new DIGStopLogCapture("*");

                var run = RunAsync(CreateService(provider, connectionString, myAdmin, adapterStopTokens, stateMachine), CancellationToken.None);
                await WaitForTheEndAsync(run, WaitTimeout, TestContext.Current.CancellationToken);

                Assert.Equal([ids[0]], myAdmin.Called);
                Assert.Empty(myAdmin.Sent);
                var queued = await queue.QueuedAsync();
                Assert.Equal(ids, queued.Select(row => row.ThirdPartyId));
                Assert.All(queued, AssertReleasedUnmarked);
                Assert.Empty(await queue.FailedAsync());
                Assert.Empty(await queue.ProvisionedAsync());
                var handled = Assert.Single(stateMachine.HandledExceptions);
                Assert.IsNotType<MyAdminProvisioningRequestNotSentException>(handled);
                Assert.Contains(logCapture.Events, logEvent => logEvent.StartsWith("Error|") && logEvent.Contains($"could not record that the provisioning request for ThirdPartyId '{ids[0]}' is about to be sent, so it was not sent"));
                Assert.DoesNotContain(logCapture.Events, logEvent => logEvent.Contains("may already be provisioned") || logEvent.Contains("may already have provisioned"));
            }
            finally
            {
                await queue.ExecuteAsync(
                    $@"ALTER TABLE gda.""Q_ProvisionDevices"" DROP CONSTRAINT IF EXISTS ""{constraintName}"";",
                    $"ALTER TABLE [gda].[Q_ProvisionDevices] DROP CONSTRAINT IF EXISTS [{constraintName}];");
            }
        }

        /// <summary>
        /// A stop that arrives before the record is marked as sent: the mark is not written, nothing is sent, the record stays
        /// claimed and unmarked (it is claimed again once its claim is stale, as before), and nothing is warned about. The
        /// service ends at once, without waiting for the grace period.
        /// </summary>
        [Theory(Timeout = 120000)]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task AStopBeforeTheRecordIsMarked_SendsNothing_AndWarnsOfNothing(string provider)
        {
            var connectionString = DigConnectionStringOrSkip(provider);
            await using var queue = await ProvisioningQueue.CreateAsync(provider, connectionString, deviceCount: 2);
            var ids = queue.ThirdPartyIds;
            using var adapterStopTokens = new AdapterStopTokens();
            var myAdmin = new HelperStandIn(async (standIn, device, cancellationToken, _, sendHooks) =>
            {
                adapterStopTokens.SignalStop();
                Assert.True(cancellationToken.IsCancellationRequested, "The service's token did not follow the adapter's stop.");
                // The helper's own check comes after the call starts; the mark's step is what must refuse.
                await sendHooks.BeforeSendAsync(cancellationToken);
                standIn.Sent.Enqueue(device.ThirdPartyId);
                return Success(device);
            });
            using var logCapture = new DIGStopLogCapture("*");

            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            var run = RunAsync(CreateService(provider, connectionString, myAdmin, adapterStopTokens), CancellationToken.None);
            var exception = await WaitForTheEndAsync(run, WaitTimeout, TestContext.Current.CancellationToken);

            Assert.True(exception is OperationCanceledException, $"The service ended with {exception?.GetType().Name ?? "no exception"}, not cancelled.");
            Assert.True(stopwatch.Elapsed < AdapterStopTokens.GracePeriod, $"The service took {stopwatch.Elapsed.TotalSeconds:0.0} s to end: it waited for the grace period.");
            Assert.Equal([ids[0]], myAdmin.Called);
            Assert.Empty(myAdmin.Sent);
            var queued = await queue.QueuedAsync();
            Assert.Equal(ids, queued.Select(row => row.ThirdPartyId));
            Assert.Equal(1, queued[0].ProcessingStatus);
            Assert.Null(queued[0].ProvisioningRequestSentUtc);
            Assert.All(queued, row => Assert.Null(row.ProvisioningRequestSentUtc));
            Assert.DoesNotContain(logCapture.Events, logEvent => logEvent.StartsWith("Warn|") && logEvent.Contains(ids[0]));
            Assert.DoesNotContain(logCapture.Events, logEvent => logEvent.StartsWith("Error|") || logEvent.StartsWith("Fatal|"));
        }

        /// <summary>
        /// MyAdmin rejects the attempt before processing it, and the stop arrives during the wait before the retry. The mark
        /// the attempt left is cleared when the rejection comes back, so the record is unmarked, nothing is warned about, and
        /// once its claim is stale the next claim takes it back as an unsent record, with one more claim attempt.
        /// </summary>
        [Theory(Timeout = 120000)]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task AnAttemptRejectedBeforeProcessing_ClearsItsMark_SoAStopInTheRetryWaitLeavesAnUnsentRecord(string provider)
        {
            var connectionString = DigConnectionStringOrSkip(provider);
            await using var queue = await ProvisioningQueue.CreateAsync(provider, connectionString, deviceCount: 1);
            var device = queue.ThirdPartyIds[0];
            DateTime? markWhileSending = null;
            DateTime? markAfterTheRejection = DateTime.MinValue;
            var waitingToRetry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var myAdmin = new HelperStandIn(async (standIn, queuedDevice, cancellationToken, _, sendHooks) =>
            {
                await standIn.SendAsync(queuedDevice, cancellationToken, sendHooks);
                markWhileSending = (await queue.QueuedAsync(device)).ProvisioningRequestSentUtc;
                // As the real helper does for a 429 or a connection that could not be made, then waits to retry.
                await sendHooks.AfterRejectedBeforeProcessingAsync();
                markAfterTheRejection = (await queue.QueuedAsync(device)).ProvisioningRequestSentUtc;
                waitingToRetry.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
                throw new InvalidOperationException("Unreachable.");
            });
            using var adapterStopTokens = new AdapterStopTokens();
            using var logCapture = new DIGStopLogCapture("*");

            var run = RunAsync(CreateService(provider, connectionString, myAdmin, adapterStopTokens), CancellationToken.None);
            await waitingToRetry.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);
            await StopAndAssertEndsCanceledAsync(run, adapterStopTokens, TimeSpan.FromSeconds(5));

            Assert.NotNull(markWhileSending);
            Assert.Null(markAfterTheRejection);
            var kept = await queue.QueuedAsync(device);
            Assert.Equal(1, kept.ProcessingStatus);
            Assert.Null(kept.ProvisioningRequestSentUtc);
            Assert.DoesNotContain(logCapture.Events, logEvent => logEvent.StartsWith("Warn|") && logEvent.Contains(device));

            await queue.BackdateAsync(device, TimeSpan.FromMinutes(31), includeMark: false);
            var reclaimed = Assert.Single(await queue.ClaimAsync(TestContext.Current.CancellationToken));
            Assert.Equal(device, reclaimed.ThirdPartyId);
            Assert.Equal(1, reclaimed.RetryCount);
            Assert.Empty(await queue.FailedAsync());
        }

        /// <summary>
        /// The mark's write fails after its timeout retries are exhausted. The request was not sent, so this is the fail-closed
        /// path - the batch released and the failure handed on - never the path for a result that could not be written,
        /// which says the device may already be provisioned.
        /// </summary>
        [Theory(Timeout = 120000)]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task AMarkWhoseWriteRanOutOfRetries_IsHandledAsNotSent_NeverAsMayAlreadyBeProvisioned(string provider)
        {
            var connectionString = DigConnectionStringOrSkip(provider);
            await using var queue = await ProvisioningQueue.CreateAsync(provider, connectionString, deviceCount: 3);
            var ids = queue.ThirdPartyIds;
            var myAdmin = new HelperStandIn((standIn, device, cancellationToken, _, sendHooks) =>
                Task.FromException<ProvisionDeviceResult>(new MyAdminProvisioningRequestNotSentException(device.ThirdPartyId, TimeoutRetriesExhausted("Simulated database failure: the mark could not be written."))));
            using var adapterStopTokens = new AdapterStopTokens();
            var stateMachine = new TestStateMachine { OnHandleException = _ => adapterStopTokens.SignalStop() };
            using var logCapture = new DIGStopLogCapture("*");

            var run = RunAsync(CreateService(provider, connectionString, myAdmin, adapterStopTokens, stateMachine), CancellationToken.None);
            await WaitForTheEndAsync(run, WaitTimeout, TestContext.Current.CancellationToken);

            Assert.Equal([ids[0]], myAdmin.Called);
            var queued = await queue.QueuedAsync();
            Assert.Equal(ids, queued.Select(row => row.ThirdPartyId));
            Assert.All(queued, AssertReleasedUnmarked);
            Assert.Empty(await queue.FailedAsync());
            var handled = Assert.Single(stateMachine.HandledExceptions);
            Assert.IsNotType<MyAdminProvisioningRequestNotSentException>(handled);
            Assert.True(DatabaseResilienceHelper.IsFailureAfterTimeoutRetriesExhausted(handled));
            Assert.Contains(logCapture.Events, logEvent => logEvent.StartsWith("Error|") && logEvent.Contains($"could not record that the provisioning request for ThirdPartyId '{ids[0]}' is about to be sent, so it was not sent"));
            Assert.DoesNotContain(logCapture.Events, logEvent => logEvent.Contains("may already be provisioned"));
        }

        /// <summary>
        /// The wiring, end to end, without live MyAdmin: the real MyAdmin helper against a loopback stand-in, the real service
        /// and a real database. The stand-in answers the first provisioning request with HTTP 429, which MyAdmin's rate
        /// limiting answers before processing a request, and the second as <paramref name="secondAnswer"/> says. During the
        /// rate limit's backoff the record is unmarked; while the second request is held, it is marked, no earlier than its
        /// claim. A timeout then leaves the outcome unknown, so the record goes to the fail table as before; a success is
        /// recorded.
        /// </summary>
        [Theory(Timeout = 180000)]
        [InlineData("PostgreSQL", "Timeout")]
        [InlineData("PostgreSQL", "Success")]
        [InlineData("SQLServer", "Timeout")]
        [InlineData("SQLServer", "Success")]
        public async Task TheRealHelper_MarksTheRecordBeforeEachRequest_AndClearsTheMarkAfterARateLimit(string provider, string secondAnswer)
        {
            var connectionString = DigConnectionStringOrSkip(provider);
            await using var queue = await ProvisioningQueue.CreateAsync(provider, connectionString, deviceCount: 1);
            var device = queue.ThirdPartyIds[0];
            using var standIn = new LoopbackMyAdmin
            {
                FirstProvisioning = LoopbackMyAdmin.Behaviour.Status,
                StatusCode = 429,
                StatusBody = LoopbackMyAdmin.RateLimitBody,
                Data = secondAnswer == "Timeout" ? LoopbackMyAdmin.Behaviour.Hold : LoopbackMyAdmin.Behaviour.Succeed
            };
            var helper = await SingleProvisioningTests.CreateAuthenticatedHelperAsync(standIn);
            using var adapterStopTokens = new AdapterStopTokens();
            var awaiter = new RecordingAwaiter(new NoPrerequisiteAwaiter());
            var stateMachine = new TestStateMachine();
            var service = CreateService(provider, connectionString, helper, adapterStopTokens, awaiter, stateMachine);

            var run = RunAsync(service, CancellationToken.None);
            await standIn.FirstDataRequest.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);

            // The 429 comes back at once, and its backoff is 5 seconds: the mark is cleared within it.
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(4);
            QueueRow duringTheBackoff;
            do
            {
                duringTheBackoff = await queue.QueuedAsync(device);
                if (duringTheBackoff.ProvisioningRequestSentUtc == null)
                {
                    break;
                }
                await Task.Delay(100, TestContext.Current.CancellationToken);
            }
            while (DateTime.UtcNow < deadline);
            Assert.Equal(1, standIn.DataCount);
            Assert.Equal(1, duringTheBackoff.ProcessingStatus);
            Assert.Null(duringTheBackoff.ProvisioningRequestSentUtc);

            if (secondAnswer == "Timeout")
            {
                // The second request is held: the record is marked while MyAdmin may be provisioning the device.
                deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
                while (standIn.DataCount < 2 && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(100, TestContext.Current.CancellationToken);
                }
                Assert.Equal(2, standIn.DataCount);
                AssertKeptAndMarked(await queue.QueuedAsync(device));

                // The request's own timeout (30 seconds) ends it: the outcome is unknown, so the device is failed, not sent
                // again, and the batch pauses.
                await awaiter.PauseStarted.Task.WaitAsync(TimeSpan.FromSeconds(90), TestContext.Current.CancellationToken);
                Assert.Empty(await queue.QueuedAsync());
                var failed = Assert.Single(await queue.FailedAsync());
                Assert.StartsWith("[Source: Middleware] MyAdmin may already have provisioned (and billed) this device: ", failed.FailureReason);
                Assert.Empty(await queue.ProvisionedAsync());
            }
            else
            {
                await awaiter.ThrottleWaitStarted.Task.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
                Assert.Equal(2, standIn.DataCount);
                Assert.Empty(await queue.QueuedAsync());
                Assert.Equal([(device, LoopbackMyAdmin.ProvisionedSerialNumber)], await queue.ProvisionedAsync());
                Assert.Empty(await queue.FailedAsync());
            }

            await StopAndAssertEndsAsync(run, adapterStopTokens, TimeSpan.FromSeconds(15));
            Assert.Equal(2, standIn.DataCount);
            Assert.Empty(stateMachine.HandledExceptions);
        }
    }
}
