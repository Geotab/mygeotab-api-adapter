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
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Tests.UnitOfWorkPartialCommitDatabaseTests;
using DIGAwaiter = GeotabDIGAdapter.IBackgroundServiceAwaiter<GeotabDIGAdapter.Services.DeviceProvisioningService>;
using DIGAdapterEnvironment = GeotabDIGAdapter.IAdapterEnvironment<MyGeotabAPIAdapter.Database.Models.DbGdaOServiceTracking>;
using DIGDelayIntervalType = GeotabDIGAdapter.DelayIntervalType;
using DIGPrerequisiteServiceChecker = GeotabDIGAdapter.IPrerequisiteServiceChecker<MyGeotabAPIAdapter.Database.Models.DbGdaOServiceTracking>;
using DIGServiceTracker = GeotabDIGAdapter.IServiceTracker<MyGeotabAPIAdapter.Database.Models.DbGdaOServiceTracking>;
using DIGState = GeotabDIGAdapter.State;
using DIGStateMachine = GeotabDIGAdapter.IStateMachine<MyGeotabAPIAdapter.Database.Models.DbGdaMiddlewareVersionInfo>;
using DIGStateReason = GeotabDIGAdapter.StateReason;
using MyAdminServerStandIn = MyGeotabAPIAdapter.Tests.GeotabDIGAdapter.Core.MyAdminAPI.MyAdminAPIHelperDataPathCancellationTests.MyAdminStandIn;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Checks how the Geotab DIG Adapter's <see cref="DeviceProvisioningService"/> stops a batch when MyAdmin may have
    /// provisioned a device without confirming it, or after a run of failed devices, and what the database holds then. The
    /// service runs against a real database, with its real claim procedure, persisters, mappers and unit of work, and a
    /// stand-in for the MyAdmin helper.
    /// <para>
    /// The device is recorded as failed, with the reason the helper gave; the batch's other claimed records are released to
    /// the queue unchanged, by id and by the claim's ProcessingStartTimeUtc, so a record another instance has reclaimed
    /// meanwhile isn't touched; and the service pauses before its next claim, without the state machine, until the stop.
    /// </para>
    /// <para>
    /// Opt-in, as <see cref="DIGDeviceProvisioningServiceStopDatabaseTests"/>: set GEOTABDIGADAPTER_TEST_POSTGRESQL_CONNECTIONSTRING
    /// and/or GEOTABDIGADAPTER_TEST_SQLSERVER_CONNECTIONSTRING to the connection string of a scratch database holding the
    /// current gda schema. Without a connection string, a test is skipped. A test refuses to run if the provisioning queue
    /// holds any record. It adds queue records whose ThirdPartyIds start with a prefix of its own, and deletes every row
    /// carrying that prefix from the queue, its fail table and the provisioned devices afterwards.
    /// </para>
    /// </summary>
    [Collection(nameof(DIGOrchestratorStopTestCollection))]
    public class DIGDeviceProvisioningServiceStoppedBatchDatabaseTests
    {
        static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(60);

        // The service's claim-attempt ceiling in these tests.
        const int MaxClaimAttempts = 5;

        // The first pause after a stopped batch.
        static readonly TimeSpan FirstPause = TimeSpan.FromMinutes(1);

        const string OutcomeUnknownMessage = "MyAdmin may already have provisioned (and billed) this device: MyAdmin did not answer ProvisionDeviceToAccount within 30 seconds. Check MyAdmin first.";

        sealed class QueueRow
        {
            public string ThirdPartyId { get; set; }
            public int ProcessingStatus { get; set; }
            public DateTime? ProcessingStartTimeUtc { get; set; }
            public int RetryCount { get; set; }
        }

        sealed class FailRow
        {
            public string ThirdPartyId { get; set; }
            public string FailureReason { get; set; }
        }

        /// <summary>
        /// The provisioning queue records a test adds, and the cleanup of every row carrying their prefix.
        /// </summary>
        sealed class ProvisioningQueue : IAsyncDisposable
        {
            readonly string provider;
            readonly string connectionString;
            readonly string prefix;

            ProvisioningQueue(string provider, string connectionString, string prefix, IReadOnlyList<string> thirdPartyIds)
            {
                this.provider = provider;
                this.connectionString = connectionString;
                this.prefix = prefix;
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

                var prefix = $"batchtest-{Guid.NewGuid().ToString("N")[..12]}-";
                var thirdPartyIds = Enumerable.Range(1, deviceCount).Select(device => $"{prefix}{device:D4}").ToList();
                var queue = new ProvisioningQueue(provider, connectionString, prefix, thirdPartyIds);

                // A millisecond apart in creation time, so that the service claims them in this order. The values are the
                // test's own, so they are written as literals, in statements of up to 500 rows.
                var createdUtc = DateTime.UtcNow.AddMinutes(-1);
                for (var start = 0; start < thirdPartyIds.Count; start += 500)
                {
                    var values = new StringBuilder();
                    for (var index = start; index < Math.Min(start + 500, thirdPartyIds.Count); index++)
                    {
                        var created = createdUtc.AddMilliseconds(index).ToString("yyyy-MM-dd HH:mm:ss.ffffff");
                        values.Append(values.Length == 0 ? "" : ", ").Append($"('{thirdPartyIds[index]}', 1, '{created}', '{created}')");
                    }
                    await connection.ExecuteAsync(Sql(provider,
                        $@"INSERT INTO gda.""Q_ProvisionDevices"" (""ThirdPartyId"", ""ProductId"", ""RecordCreationTimeUtc"", ""RecordLastChangedUtc"") VALUES {values};",
                        $"INSERT INTO [gda].[Q_ProvisionDevices] (ThirdPartyId, ProductId, RecordCreationTimeUtc, RecordLastChangedUtc) VALUES {values};"));
                }
                return queue;
            }

            public async Task<List<QueueRow>> QueuedAsync()
            {
                using var connection = OpenConnection(provider, connectionString);
                var rows = await connection.QueryAsync<QueueRow>(Sql(provider,
                    @"SELECT ""ThirdPartyId"", CAST(""ProcessingStatus"" AS integer) AS ""ProcessingStatus"", ""ProcessingStartTimeUtc"", CAST(""RetryCount"" AS integer) AS ""RetryCount"" FROM gda.""Q_ProvisionDevices"" WHERE ""ThirdPartyId"" LIKE @Pattern ORDER BY ""ThirdPartyId"";",
                    "SELECT ThirdPartyId, CAST(ProcessingStatus AS int) AS ProcessingStatus, ProcessingStartTimeUtc, CAST(RetryCount AS int) AS RetryCount FROM [gda].[Q_ProvisionDevices] WHERE ThirdPartyId LIKE @Pattern ORDER BY ThirdPartyId;"),
                    new { Pattern = prefix + "%" });
                return rows.ToList();
            }

            public async Task<List<FailRow>> FailedAsync()
            {
                using var connection = OpenConnection(provider, connectionString);
                var rows = await connection.QueryAsync<FailRow>(Sql(provider,
                    @"SELECT ""ThirdPartyId"", ""FailureReason"" FROM gda.""Q_ProvisionDevicesFail"" WHERE ""ThirdPartyId"" LIKE @Pattern ORDER BY ""ThirdPartyId"";",
                    "SELECT ThirdPartyId, FailureReason FROM [gda].[Q_ProvisionDevicesFail] WHERE ThirdPartyId LIKE @Pattern ORDER BY ThirdPartyId;"),
                    new { Pattern = prefix + "%" });
                return rows.ToList();
            }

            /// <summary>
            /// Makes a record look claimed by a process that stopped at the given time, with the given claim count.
            /// </summary>
            public async Task SetClaimAsync(string thirdPartyId, DateTime claimedAtUtc, int retryCount)
            {
                using var connection = OpenConnection(provider, connectionString);
                await connection.ExecuteAsync(Sql(provider,
                    @"UPDATE gda.""Q_ProvisionDevices"" SET ""ProcessingStatus"" = 1, ""ProcessingStartTimeUtc"" = @ClaimedAtUtc, ""RetryCount"" = @RetryCount WHERE ""ThirdPartyId"" = @ThirdPartyId;",
                    "UPDATE [gda].[Q_ProvisionDevices] SET ProcessingStatus = 1, ProcessingStartTimeUtc = @ClaimedAtUtc, RetryCount = @RetryCount WHERE ThirdPartyId = @ThirdPartyId;"),
                    new { ThirdPartyId = thirdPartyId, ClaimedAtUtc = DateTime.SpecifyKind(claimedAtUtc, DateTimeKind.Unspecified), RetryCount = retryCount });
            }

            /// <summary>
            /// Records a provisioned device for the given ThirdPartyId, as an earlier provisioning of it would have.
            /// </summary>
            public async Task AddProvisionedDeviceAsync(string thirdPartyId, string geotabSerialNumber)
            {
                using var connection = OpenConnection(provider, connectionString);
                await connection.ExecuteAsync(Sql(provider,
                    @"INSERT INTO gda.""ProvisionedDevices"" (""ThirdPartyId"", ""GeotabSerialNumber"", ""IsOkayToSendDataToGeotab"", ""RecordLastChangedUtc"") VALUES (@ThirdPartyId, @GeotabSerialNumber, false, @NowUtc);",
                    "INSERT INTO [gda].[ProvisionedDevices] (ThirdPartyId, GeotabSerialNumber, IsOkayToSendDataToGeotab, RecordLastChangedUtc) VALUES (@ThirdPartyId, @GeotabSerialNumber, 0, @NowUtc);"),
                    new { ThirdPartyId = thirdPartyId, GeotabSerialNumber = geotabSerialNumber, NowUtc = DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Unspecified) });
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
                        new { Pattern = prefix + "%" });
                }
            }
        }

        /// <summary>
        /// Stands in for the MyAdmin helper: answers each provisioning as <c>answer</c> says, at once, and records the
        /// ThirdPartyId of every device sent. When <c>failBeforeSending</c> gives an exception for a device, the stand-in
        /// throws it before the caller's step before the request, as the real helper does for a failure before it sends
        /// anything (no login yet, for example), and sends nothing.
        /// </summary>
        sealed class MyAdminStandIn
        {
            readonly Func<DbGdaQProvisionDevice, Task<ProvisionDeviceResult>> answer;
            readonly Func<DbGdaQProvisionDevice, Exception> failBeforeSending;

            public MyAdminStandIn(Func<DbGdaQProvisionDevice, Task<ProvisionDeviceResult>> answer, Func<DbGdaQProvisionDevice, Exception> failBeforeSending = null)
            {
                this.answer = answer;
                this.failBeforeSending = failBeforeSending;
                Helper = new Mock<IMyAdminAPIHelper>();
                Helper
                    .Setup(helper => helper.ProvisionDeviceToAccountAsync(It.IsAny<DbGdaQProvisionDevice>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<CancellationToken>(), It.IsAny<ProvisioningSendHooks>()))
                    .Returns((DbGdaQProvisionDevice device, int _, CancellationToken cancellationToken, CancellationToken _, ProvisioningSendHooks sendHooks) => ProvisionAsync(device, cancellationToken, sendHooks));
            }

            public Mock<IMyAdminAPIHelper> Helper { get; }
            public ConcurrentQueue<string> Sent { get; } = new();

            async Task<ProvisionDeviceResult> ProvisionAsync(DbGdaQProvisionDevice device, CancellationToken cancellationToken, ProvisioningSendHooks sendHooks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (failBeforeSending?.Invoke(device) is { } failure)
                {
                    throw failure;
                }
                // Like the real helper: the caller's step before the request first; a failure of it, wrapped, sends nothing.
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
                Sent.Enqueue(device.ThirdPartyId);
                return await answer(device);
            }
        }

        static ProvisionDeviceResult Success(DbGdaQProvisionDevice device) => new() { IsSuccess = true, GeotabSerialNumber = "G9" + device.ThirdPartyId[^4..] };

        static ProvisionDeviceResult OutcomeUnknown() => new() { IsSuccess = false, ErrorMessage = OutcomeUnknownMessage, ErrorSource = ErrorSource.Middleware, MayHaveBeenProvisioned = true };

        // MyAdmin's answer of the given type, as the helper returns it.
        static ProvisionDeviceResult MyAdminAnswer(string type, string message) => new()
        {
            IsSuccess = false,
            ErrorMessage = $"WebServerInvoker exception in a call to 'ProvisionDeviceToAccount': '{type} {type}: {type}: {message}'",
            ErrorSource = ErrorSource.Middleware
        };

        /// <summary>
        /// Wraps an awaiter, recording each interval wait the service asks for. A wait longer than 30 seconds is a pause.
        /// </summary>
        sealed class RecordingAwaiter : DIGAwaiter
        {
            readonly DIGAwaiter inner;

            public RecordingAwaiter(DIGAwaiter inner) => this.inner = inner;

            public ConcurrentQueue<TimeSpan> IntervalWaits { get; } = new();
            public TaskCompletionSource<TimeSpan> PauseStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource ThrottleWaitStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public int PauseWaits => IntervalWaits.Count(wait => wait > TimeSpan.FromSeconds(30));

            public bool ServiceIsPausedForDatabaseMaintenance => inner.ServiceIsPausedForDatabaseMaintenance;
            public string ServiceName => inner.ServiceName;

            public Task WaitForConfiguredIntervalAsync(TimeSpan delayTimeSpan, DIGDelayIntervalType intervalType, CancellationToken cancellationToken)
            {
                IntervalWaits.Enqueue(delayTimeSpan);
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
        /// Wraps an awaiter, recording each pause the service asks for, and ends each of the first <c>pausesToSkip</c> pauses
        /// at once by moving the service's resume time to the past, so that a test sees the pauses of several batches
        /// stopped in a row without waiting them out. Later pauses are waited as the inner awaiter waits them.
        /// </summary>
        sealed class PauseSkippingAwaiter : DIGAwaiter
        {
            static readonly FieldInfo ResumeAtUtcField = typeof(DeviceProvisioningService).GetField("resumeAtUtc", BindingFlags.Instance | BindingFlags.NonPublic);

            readonly DIGAwaiter inner;
            readonly int pausesToSkip;

            public PauseSkippingAwaiter(DIGAwaiter inner, int pausesToSkip)
            {
                this.inner = inner;
                this.pausesToSkip = pausesToSkip;
            }

            public DeviceProvisioningService Service { get; set; }
            public ConcurrentQueue<TimeSpan> Pauses { get; } = new();
            public TaskCompletionSource FirstPauseNotSkipped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public bool ServiceIsPausedForDatabaseMaintenance => inner.ServiceIsPausedForDatabaseMaintenance;
            public string ServiceName => inner.ServiceName;

            public Task WaitForConfiguredIntervalAsync(TimeSpan delayTimeSpan, DIGDelayIntervalType intervalType, CancellationToken cancellationToken)
            {
                if (delayTimeSpan > TimeSpan.FromSeconds(30))
                {
                    Pauses.Enqueue(delayTimeSpan);
                    if (Pauses.Count <= pausesToSkip)
                    {
                        // Called on the service's own flow, while it waits: nothing else touches the field meanwhile.
                        ResumeAtUtcField.SetValue(Service, (DateTime?)DateTime.UtcNow.AddSeconds(-1));
                        return Task.CompletedTask;
                    }
                    FirstPauseNotSkipped.TrySetResult();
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
        /// The fail table's real persister, whose first write fails with a database error that is neither a timeout nor
        /// one the transaction policy retries.
        /// </summary>
        sealed class FailingOnceFailPersister : IGenericEntityPersister<DbGdaQProvisionDeviceFail>
        {
            public const string FailureMessage = "Simulated database failure: the insert was refused.";

            readonly GenericEntityPersister<DbGdaQProvisionDeviceFail> inner = new(new EntityPersistenceLogger());
            int writes;

            public Task PersistEntitiesToDatabaseAsync(IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> adapterContext, IEnumerable<DbGdaQProvisionDeviceFail> entitiesToPersist, CancellationTokenSource cancellationTokenSource, global::MyGeotabAPIAdapter.Logging.LogLevel logLevel, bool logPersistenceOperationDetails = true, bool useStandaloneDbConnection = false)
            {
                if (Interlocked.Increment(ref writes) == 1)
                {
                    return Task.FromException(new InvalidOperationException(FailureMessage));
                }
                return inner.PersistEntitiesToDatabaseAsync(adapterContext, entitiesToPersist, cancellationTokenSource, logLevel, logPersistenceOperationDetails, useStandaloneDbConnection);
            }
        }

        /// <summary>
        /// The provisioned devices' real persister, whose first write fails with a database error that is neither a timeout
        /// nor one the transaction policy retries.
        /// </summary>
        sealed class FailingOnceProvisionedDevicePersister : IGenericEntityPersister<DbGdaProvisionedDevice>
        {
            public const string FailureMessage = "Simulated database failure: the provisioned device's insert was refused.";

            readonly GenericEntityPersister<DbGdaProvisionedDevice> inner = new(new EntityPersistenceLogger());
            int writes;

            public Task PersistEntitiesToDatabaseAsync(IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> adapterContext, IEnumerable<DbGdaProvisionedDevice> entitiesToPersist, CancellationTokenSource cancellationTokenSource, global::MyGeotabAPIAdapter.Logging.LogLevel logLevel, bool logPersistenceOperationDetails = true, bool useStandaloneDbConnection = false)
            {
                if (Interlocked.Increment(ref writes) == 1)
                {
                    return Task.FromException(new InvalidOperationException(FailureMessage));
                }
                return inner.PersistEntitiesToDatabaseAsync(adapterContext, entitiesToPersist, cancellationTokenSource, logLevel, logPersistenceOperationDetails, useStandaloneDbConnection);
            }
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
        /// A state machine whose state and reasons a test sets, which records what the service tells it.
        /// </summary>
        sealed class TestStateMachine : DIGStateMachine
        {
            readonly ConcurrentDictionary<DIGStateReason, bool> activeReasons = new();

            public DIGState CurrentState => activeReasons.IsEmpty ? DIGState.Normal : DIGState.Waiting;
            public string Id => "test";
            public ConcurrentQueue<Exception> HandledExceptions { get; } = new();
            public ConcurrentQueue<DIGStateReason> ReasonsSet { get; } = new();
            public Action<Exception> OnHandleException { get; init; }

            public void SetReasonForTheTest(DIGStateReason stateReason, bool isActive)
            {
                if (isActive)
                {
                    activeReasons[stateReason] = true;
                }
                else
                {
                    activeReasons.TryRemove(stateReason, out _);
                }
            }

            public IReadOnlyCollection<DIGStateReason> GetActiveStateReasons() => activeReasons.Keys.ToList();
            public string GetServicesNotYetPausedForDbMaintenance() => string.Empty;
            public string GetServicesNotYetRegistered() => string.Empty;
            public IReadOnlyDictionary<string, bool> GetServicePauseStatuses() => new Dictionary<string, bool>();
            public void HandleException(Exception exception, NLogLogLevelName logLevel)
            {
                HandledExceptions.Enqueue(exception);
                OnHandleException?.Invoke(exception);
            }
            public Task<bool> IsAdapterDatabaseAccessibleAsync(IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context) => Task.FromResult(true);
            public bool IsStateReasonActive(DIGStateReason stateReason) => activeReasons.ContainsKey(stateReason);
            public void RegisterService(string serviceName, bool participateInDatabaseMaintenancePauses) { }
            public void SetStateReason(DIGStateReason stateReason, bool isActive) => ReasonsSet.Enqueue(stateReason);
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
        /// stand-in, the given awaiter and state machine, and a service tracker that records nothing. A test may give the
        /// fail table's or the provisioned devices' persister in place of the real one, or a MyAdmin helper in place of the
        /// stand-in's.
        /// </summary>
        static DeviceProvisioningService CreateService(string provider, string connectionString, MyAdminStandIn myAdmin, AdapterStopTokens adapterStopTokens, DIGAwaiter awaiter, DIGStateMachine stateMachine,
            IGenericEntityPersister<DbGdaQProvisionDeviceFail> failPersister = null, IGenericEntityPersister<DbGdaProvisionedDevice> provisionedDevicePersister = null, IMyAdminAPIHelper myAdminHelper = null)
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
                awaiter, new ExceptionHelper(), myAdminHelper ?? myAdmin.Helper.Object, serviceTracker.Object, stateMachine, CreateContext(provider, connectionString),
                new GenericEntityPersister<DbGdaQProvisionDevice>(new EntityPersistenceLogger()),
                failPersister ?? new GenericEntityPersister<DbGdaQProvisionDeviceFail>(new EntityPersistenceLogger()),
                provisionedDevicePersister ?? new GenericEntityPersister<DbGdaProvisionedDevice>(new EntityPersistenceLogger()),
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

        /// <summary>
        /// Signals the adapter's stop and checks that the service ends cancelled, promptly: its pause ends with the stop.
        /// </summary>
        static async Task StopAndAssertEndsCanceledAsync(Task run, AdapterStopTokens adapterStopTokens)
        {
            adapterStopTokens.SignalStop();
            var limit = TimeSpan.FromSeconds(10);
            var exception = await Record.ExceptionAsync(() => run.WaitAsync(limit, TestContext.Current.CancellationToken));
            Assert.True(exception is OperationCanceledException, $"The service did not end cancelled within {limit.TotalSeconds:0} seconds of the stop: {exception?.GetType().Name ?? "it ended without an exception"}.");
        }

        static void AssertReleased(QueueRow row)
        {
            Assert.True(row.ProcessingStatus == 0 && row.ProcessingStartTimeUtc == null, $"The record '{row.ThirdPartyId}' is not released: ProcessingStatus {row.ProcessingStatus}, ProcessingStartTimeUtc {row.ProcessingStartTimeUtc:O}.");
        }

        [Theory]
        [InlineData(1, 1)]
        [InlineData(2, 2)]
        [InlineData(3, 5)]
        [InlineData(4, 10)]
        [InlineData(9, 10)]
        public void GetStoppedBatchPause_GrowsThroughOneTwoAndFiveMinutes_ToTen(int consecutiveStoppedBatches, int expectedMinutes)
        {
            Assert.Equal(TimeSpan.FromMinutes(expectedMinutes), DeviceProvisioningService.GetStoppedBatchPause(consecutiveStoppedBatches));
        }

        /// <summary>
        /// MyAdmin may have provisioned the first of three devices: it is recorded as failed with the helper's reason, the
        /// other two are released unchanged and never sent, and the service pauses, without the state machine, until the
        /// stop.
        /// </summary>
        [Theory(Timeout = 120000)]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task AnOutcomeUnknownProvisioning_StopsTheBatch_ReleasesTheOtherRecordsUnchanged_AndPausesUntilTheStop(string provider)
        {
            var connectionString = DigConnectionStringOrSkip(provider);
            await using var queue = await ProvisioningQueue.CreateAsync(provider, connectionString, deviceCount: 3);
            var myAdmin = new MyAdminStandIn(device => Task.FromResult(device.ThirdPartyId == queue.ThirdPartyIds[0] ? OutcomeUnknown() : Success(device)));
            using var adapterStopTokens = new AdapterStopTokens();
            var awaiter = new RecordingAwaiter(new NoPrerequisiteAwaiter());
            var stateMachine = new TestStateMachine();
            var service = CreateService(provider, connectionString, myAdmin, adapterStopTokens, awaiter, stateMachine);
            using var logCapture = new DIGStopLogCapture("*");

            var run = RunAsync(service, CancellationToken.None);
            var pause = await awaiter.PauseStarted.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);

            Assert.InRange(pause, FirstPause - TimeSpan.FromSeconds(5), FirstPause);
            Assert.Equal([queue.ThirdPartyIds[0]], myAdmin.Sent);
            var failed = Assert.Single(await queue.FailedAsync());
            Assert.Equal(queue.ThirdPartyIds[0], failed.ThirdPartyId);
            Assert.Equal($"[Source: Middleware] {OutcomeUnknownMessage}", failed.FailureReason);
            var queued = await queue.QueuedAsync();
            Assert.Equal(queue.ThirdPartyIds.Skip(1), queued.Select(row => row.ThirdPartyId));
            Assert.All(queued, row =>
            {
                AssertReleased(row);
                Assert.Equal(0, row.RetryCount);
            });
            Assert.Contains(logCapture.Events, logEvent => logEvent.StartsWith($"Warn|Provisioning paused for 1 min: MyAdmin did not confirm whether it provisioned the device with ThirdPartyId '{queue.ThirdPartyIds[0]}'") && logEvent.EndsWith("The other 2 claimed devices were released and will be provisioned after the pause."));

            await StopAndAssertEndsCanceledAsync(run, adapterStopTokens);
            Assert.Single(myAdmin.Sent);
            Assert.Empty(stateMachine.HandledExceptions);
            Assert.Empty(stateMachine.ReasonsSet);
            Assert.DoesNotContain(logCapture.Events, logEvent => logEvent.StartsWith("Error|") || logEvent.StartsWith("Fatal|"));
        }

        /// <summary>
        /// While MyAdmin was provisioning the first device, another instance reclaimed the third record (a claim stamp of
        /// its own): only the second is released, and the third is left to that instance.
        /// </summary>
        [Theory(Timeout = 120000)]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task ARecordReclaimedMeanwhile_IsNotReleased(string provider)
        {
            var connectionString = DigConnectionStringOrSkip(provider);
            await using var queue = await ProvisioningQueue.CreateAsync(provider, connectionString, deviceCount: 3);
            var otherClaimUtc = DateTime.UtcNow.AddSeconds(30);
            var myAdmin = new MyAdminStandIn(async device =>
            {
                await queue.SetClaimAsync(queue.ThirdPartyIds[2], otherClaimUtc, retryCount: 1);
                return OutcomeUnknown();
            });
            using var adapterStopTokens = new AdapterStopTokens();
            var awaiter = new RecordingAwaiter(new NoPrerequisiteAwaiter());
            var service = CreateService(provider, connectionString, myAdmin, adapterStopTokens, awaiter, new TestStateMachine());
            using var logCapture = new DIGStopLogCapture("*");

            var run = RunAsync(service, CancellationToken.None);
            await awaiter.PauseStarted.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);

            var queued = await queue.QueuedAsync();
            Assert.Equal(queue.ThirdPartyIds.Skip(1), queued.Select(row => row.ThirdPartyId));
            AssertReleased(queued[0]);
            Assert.Equal(1, queued[1].ProcessingStatus);
            Assert.NotNull(queued[1].ProcessingStartTimeUtc);
            Assert.Equal(1, queued[1].RetryCount);
            Assert.Contains(logCapture.Events, logEvent => logEvent.StartsWith("Warn|Only 1 of the 2 claimed records"));
            Assert.Contains(logCapture.Events, logEvent => logEvent.StartsWith("Warn|Provisioning paused for 1 min:") && logEvent.Contains("could not all be released"));

            await StopAndAssertEndsCanceledAsync(run, adapterStopTokens);
            Assert.Single(myAdmin.Sent);
        }

        /// <summary>
        /// 2,200 claimed records, more than SQL Server takes as parameters of one statement: all 2,199 the batch didn't attempt
        /// are released.
        /// </summary>
        [Theory(Timeout = 180000)]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task ReleasingMoreRecordsThanOneStatementTakes_ReleasesThemAll(string provider)
        {
            var connectionString = DigConnectionStringOrSkip(provider);
            await using var queue = await ProvisioningQueue.CreateAsync(provider, connectionString, deviceCount: 2200);
            var myAdmin = new MyAdminStandIn(device => Task.FromResult(OutcomeUnknown()));
            using var adapterStopTokens = new AdapterStopTokens();
            var awaiter = new RecordingAwaiter(new NoPrerequisiteAwaiter());
            var service = CreateService(provider, connectionString, myAdmin, adapterStopTokens, awaiter, new TestStateMachine());
            using var logCapture = new DIGStopLogCapture("*");

            var run = RunAsync(service, CancellationToken.None);
            await awaiter.PauseStarted.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);

            var queued = await queue.QueuedAsync();
            Assert.Equal(2199, queued.Count);
            Assert.All(queued, row =>
            {
                AssertReleased(row);
                Assert.Equal(0, row.RetryCount);
            });
            Assert.Single(await queue.FailedAsync());
            Assert.Contains(logCapture.Events, logEvent => logEvent.StartsWith("Warn|Provisioning paused for 1 min:") && logEvent.EndsWith("The other 2199 claimed devices were released and will be provisioned after the pause."));

            await StopAndAssertEndsCanceledAsync(run, adapterStopTokens);
            Assert.Single(myAdmin.Sent);
        }

        /// <summary>
        /// The second record was claimed by a process that stopped, with one claim attempt left: this batch reclaims it,
        /// which reaches the ceiling. Released, it is set just below the ceiling, so the next claim's sweep doesn't move it
        /// to the fail table before it is ever attempted.
        /// </summary>
        [Theory(Timeout = 120000)]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task ARecordReclaimedAtTheClaimCeiling_IsReleasedJustBelowIt(string provider)
        {
            var connectionString = DigConnectionStringOrSkip(provider);
            await using var queue = await ProvisioningQueue.CreateAsync(provider, connectionString, deviceCount: 3);
            await queue.SetClaimAsync(queue.ThirdPartyIds[1], DateTime.UtcNow.AddMinutes(-31), retryCount: MaxClaimAttempts - 1);
            var myAdmin = new MyAdminStandIn(device => Task.FromResult(OutcomeUnknown()));
            using var adapterStopTokens = new AdapterStopTokens();
            var awaiter = new RecordingAwaiter(new NoPrerequisiteAwaiter());
            var service = CreateService(provider, connectionString, myAdmin, adapterStopTokens, awaiter, new TestStateMachine());

            var run = RunAsync(service, CancellationToken.None);
            await awaiter.PauseStarted.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);

            Assert.Equal([queue.ThirdPartyIds[0]], myAdmin.Sent);
            var queued = await queue.QueuedAsync();
            Assert.Equal(queue.ThirdPartyIds.Skip(1), queued.Select(row => row.ThirdPartyId));
            Assert.All(queued, AssertReleased);
            Assert.Equal(MaxClaimAttempts - 1, queued[0].RetryCount);
            Assert.Equal(0, queued[1].RetryCount);
            Assert.Equal([queue.ThirdPartyIds[0]], (await queue.FailedAsync()).Select(row => row.ThirdPartyId));

            await StopAndAssertEndsCanceledAsync(run, adapterStopTokens);
        }

        /// <summary>
        /// MyAdmin rejects the first device (its verdict on the device, which doesn't count), then ten in a row fail before
        /// anything is sent: the batch stops after the tenth, which is recorded as failed, and the last two are released.
        /// </summary>
        [Theory(Timeout = 120000)]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task TenFailedDevicesInARow_StopTheBatch_NotCountingMyAdminsRejectionOfADevice(string provider)
        {
            var connectionString = DigConnectionStringOrSkip(provider);
            await using var queue = await ProvisioningQueue.CreateAsync(provider, connectionString, deviceCount: 13);
            var myAdmin = new MyAdminStandIn(
                device => Task.FromResult(MyAdminAnswer("MyAdminException", "ERP Account is invalid")),
                failBeforeSending: device => device.ThirdPartyId == queue.ThirdPartyIds[0] ? null : new InvalidOperationException("Simulated failure before the request was sent."));
            using var adapterStopTokens = new AdapterStopTokens();
            var awaiter = new RecordingAwaiter(new NoPrerequisiteAwaiter());
            var service = CreateService(provider, connectionString, myAdmin, adapterStopTokens, awaiter, new TestStateMachine());
            using var logCapture = new DIGStopLogCapture("*");

            var run = RunAsync(service, CancellationToken.None);
            await awaiter.PauseStarted.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);

            Assert.Equal([queue.ThirdPartyIds[0]], myAdmin.Sent);
            Assert.Equal(queue.ThirdPartyIds.Take(11), (await queue.FailedAsync()).Select(row => row.ThirdPartyId));
            var queued = await queue.QueuedAsync();
            Assert.Equal(queue.ThirdPartyIds.Skip(11), queued.Select(row => row.ThirdPartyId));
            Assert.All(queued, AssertReleased);
            Assert.Contains(logCapture.Events, logEvent => logEvent.StartsWith($"Warn|Provisioning paused for 1 min: 10 devices in a row failed to provision, the last one, with ThirdPartyId '{queue.ThirdPartyIds[10]}', with: [Source: Middleware] Simulated failure before the request was sent."));

            await StopAndAssertEndsCanceledAsync(run, adapterStopTokens);
        }

        /// <summary>
        /// Through the real MyAdmin helper, MyAdmin rejects the promo code of every one of twelve devices, its verdict on each
        /// device, which it gives after it has created the device. Each fails, with a reason that says MyAdmin may already
        /// have provisioned it, and the batch is neither stopped nor followed by a pause.
        /// </summary>
        [Theory(Timeout = 120000)]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task MyAdminsRejectionsOfDevices_FailEachDevice_WithoutStoppingTheBatch(string provider)
        {
            var connectionString = DigConnectionStringOrSkip(provider);
            await using var queue = await ProvisioningQueue.CreateAsync(provider, connectionString, deviceCount: 12);
            using var myAdminServer = new MyAdminServerStandIn { Data = MyAdminServerStandIn.Behaviour.MyAdminError, ErrorType = "MyAdminException", ErrorMessage = "Promo Code SPRING25 is not valid for account ERP01" };
            var helper = await global::MyGeotabAPIAdapter.Tests.GeotabDIGAdapter.Core.MyAdminAPI.MyAdminAPIHelperSingleProvisioningTests.CreateAuthenticatedHelperAsync(myAdminServer);
            using var adapterStopTokens = new AdapterStopTokens();
            var awaiter = new RecordingAwaiter(new NoPrerequisiteAwaiter());
            var service = CreateService(provider, connectionString, null, adapterStopTokens, awaiter, new TestStateMachine(), myAdminHelper: helper);
            using var logCapture = new DIGStopLogCapture("*");

            var run = RunAsync(service, CancellationToken.None);
            // The batch, then an empty claim, then the usual wait.
            await awaiter.ThrottleWaitStarted.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);

            Assert.Equal(12, myAdminServer.DataCount);
            var failed = await queue.FailedAsync();
            Assert.Equal(queue.ThirdPartyIds, failed.Select(row => row.ThirdPartyId));
            Assert.All(failed, row =>
            {
                Assert.StartsWith($"[Source: Middleware] {MayHaveBeenProvisionedPhrase}: MyAdmin rejected the promo code after it had created the device: ", row.FailureReason);
                Assert.Contains("Promo Code SPRING25 is not valid for account ERP01", row.FailureReason);
            });
            Assert.Empty(await queue.QueuedAsync());
            Assert.Equal(0, awaiter.PauseWaits);
            Assert.DoesNotContain(logCapture.Events, logEvent => logEvent.Contains("Provisioning paused"));

            await StopAndAssertEndsCanceledAsync(run, adapterStopTokens);
        }

        /// <summary>
        /// Through the real MyAdmin helper, MyAdmin rejects the promo code of the first of two devices, and recording that
        /// fails once with a database error that is not a timeout. The fail row written instead keeps the reason, which says
        /// MyAdmin may already have provisioned the device; it is still MyAdmin's verdict, so the batch carries on.
        /// </summary>
        [Theory(Timeout = 120000)]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task AFailureToRecordMyAdminsRejectionOfThePromoCode_KeepsItsReason_AndTheBatchCarriesOn(string provider)
        {
            var connectionString = DigConnectionStringOrSkip(provider);
            await using var queue = await ProvisioningQueue.CreateAsync(provider, connectionString, deviceCount: 2);
            using var myAdminServer = new MyAdminServerStandIn { Data = MyAdminServerStandIn.Behaviour.MyAdminError, ErrorType = "MyAdminException", ErrorMessage = "Promo Code SPRING25 is not valid for account ERP01" };
            var helper = await global::MyGeotabAPIAdapter.Tests.GeotabDIGAdapter.Core.MyAdminAPI.MyAdminAPIHelperSingleProvisioningTests.CreateAuthenticatedHelperAsync(myAdminServer);
            using var adapterStopTokens = new AdapterStopTokens();
            var awaiter = new RecordingAwaiter(new NoPrerequisiteAwaiter());
            var service = CreateService(provider, connectionString, null, adapterStopTokens, awaiter, new TestStateMachine(), new FailingOnceFailPersister(), myAdminHelper: helper);

            var run = RunAsync(service, CancellationToken.None);
            await awaiter.ThrottleWaitStarted.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);

            Assert.Equal(2, myAdminServer.DataCount);
            var failed = await queue.FailedAsync();
            Assert.Equal(queue.ThirdPartyIds, failed.Select(row => row.ThirdPartyId));
            Assert.StartsWith($"[Source: Middleware] {MayHaveBeenProvisionedPhrase}: MyAdmin rejected the promo code after it had created the device: ", failed[0].FailureReason);
            Assert.EndsWith($" Recording that result then failed: [Source: Middleware] {FailingOnceFailPersister.FailureMessage}", failed[0].FailureReason);
            Assert.DoesNotContain("Recording that result then failed", failed[1].FailureReason);
            Assert.Equal(0, awaiter.PauseWaits);

            await StopAndAssertEndsCanceledAsync(run, adapterStopTokens);
        }

        /// <summary>
        /// MyAdmin answered that the session had expired and the login to renew it failed, so the helper throws a
        /// <see cref="MyAdminConnectionException"/>: MyAdmin rejected the request before processing it. The device and the
        /// unattempted ones are released unchanged, and the exception goes to the state machine as before.
        /// </summary>
        [Theory(Timeout = 120000)]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task AFailedReLogin_ReleasesTheRecordAndEveryUnattemptedOne_AndIsHandledAsBefore(string provider)
        {
            var connectionString = DigConnectionStringOrSkip(provider);
            await using var queue = await ProvisioningQueue.CreateAsync(provider, connectionString, deviceCount: 3);
            var myAdmin = new MyAdminStandIn(device => Task.FromException<ProvisionDeviceResult>(new MyAdminConnectionException("re-login failed")));
            using var adapterStopTokens = new AdapterStopTokens();
            // Stops the service once the exception is handled, before it claims again.
            var stateMachine = new TestStateMachine { OnHandleException = _ => adapterStopTokens.SignalStop() };
            var service = CreateService(provider, connectionString, myAdmin, adapterStopTokens, new RecordingAwaiter(new NoPrerequisiteAwaiter()), stateMachine);

            var run = RunAsync(service, CancellationToken.None);
            await Record.ExceptionAsync(() => run.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken));

            Assert.True(run.IsCompleted, "The service did not end after the stop.");
            Assert.Equal([queue.ThirdPartyIds[0]], myAdmin.Sent);
            Assert.IsType<MyAdminConnectionException>(Assert.Single(stateMachine.HandledExceptions));
            var queued = await queue.QueuedAsync();
            Assert.Equal(queue.ThirdPartyIds, queued.Select(row => row.ThirdPartyId));
            Assert.All(queued, row =>
            {
                AssertReleased(row);
                Assert.Equal(0, row.RetryCount);
            });
            Assert.Empty(await queue.FailedAsync());
        }

        /// <summary>
        /// Two batches stop in a row, each on a device whose outcome MyAdmin did not confirm: the pause grows from 1 minute to
        /// 2. The third batch provisions some devices before it stops on another: after 5 in a row, the pause starts again
        /// from 1 minute; after only 4, it carries on growing, to 5 minutes. Each pause but the last is ended at once.
        /// </summary>
        [Theory(Timeout = 120000)]
        [InlineData("PostgreSQL", 5, 1)]
        [InlineData("PostgreSQL", 4, 5)]
        [InlineData("SQLServer", 5, 1)]
        [InlineData("SQLServer", 4, 5)]
        public async Task ThePause_GrowsAcrossBatchesStoppedInARow_AndStartsAgainAfterFiveSuccessesInARow(string provider, int successesBeforeTheThirdStop, int expectedThirdPauseMinutes)
        {
            var connectionString = DigConnectionStringOrSkip(provider);
            var deviceCount = 2 + successesBeforeTheThirdStop + 1;
            await using var queue = await ProvisioningQueue.CreateAsync(provider, connectionString, deviceCount);
            var outcomeUnknownDevices = new HashSet<string> { queue.ThirdPartyIds[0], queue.ThirdPartyIds[1], queue.ThirdPartyIds[deviceCount - 1] };
            var myAdmin = new MyAdminStandIn(device => Task.FromResult(outcomeUnknownDevices.Contains(device.ThirdPartyId) ? OutcomeUnknown() : Success(device)));
            using var adapterStopTokens = new AdapterStopTokens();
            var awaiter = new PauseSkippingAwaiter(new NoPrerequisiteAwaiter(), pausesToSkip: 2);
            var service = CreateService(provider, connectionString, myAdmin, adapterStopTokens, awaiter, new TestStateMachine());
            awaiter.Service = service;

            var run = RunAsync(service, CancellationToken.None);
            await awaiter.FirstPauseNotSkipped.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);

            var pauses = awaiter.Pauses.ToList();
            Assert.Equal(3, pauses.Count);
            var tolerance = TimeSpan.FromSeconds(5);
            Assert.InRange(pauses[0], TimeSpan.FromMinutes(1) - tolerance, TimeSpan.FromMinutes(1));
            Assert.InRange(pauses[1], TimeSpan.FromMinutes(2) - tolerance, TimeSpan.FromMinutes(2));
            Assert.InRange(pauses[2], TimeSpan.FromMinutes(expectedThirdPauseMinutes) - tolerance, TimeSpan.FromMinutes(expectedThirdPauseMinutes));
            Assert.Equal(queue.ThirdPartyIds, myAdmin.Sent);
            Assert.Empty(await queue.QueuedAsync());
            Assert.Equal(outcomeUnknownDevices.OrderBy(id => id, StringComparer.Ordinal), (await queue.FailedAsync()).Select(row => row.ThirdPartyId));

            await StopAndAssertEndsCanceledAsync(run, adapterStopTokens);
        }

        /// <summary>
        /// MyAdmin did not confirm whether it provisioned the first device, and recording that fails with a database error
        /// that is not a timeout. The fail row written instead keeps the reason that MyAdmin may already have provisioned the
        /// device, and the batch stops: the other records are released, and the service pauses.
        /// </summary>
        [Theory(Timeout = 120000)]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task AFailureToRecordAnOutcomeUnknownProvisioning_KeepsItsReason_AndStopsTheBatch(string provider)
        {
            var connectionString = DigConnectionStringOrSkip(provider);
            await using var queue = await ProvisioningQueue.CreateAsync(provider, connectionString, deviceCount: 3);
            var myAdmin = new MyAdminStandIn(device => Task.FromResult(OutcomeUnknown()));
            using var adapterStopTokens = new AdapterStopTokens();
            var awaiter = new RecordingAwaiter(new NoPrerequisiteAwaiter());
            var service = CreateService(provider, connectionString, myAdmin, adapterStopTokens, awaiter, new TestStateMachine(), new FailingOnceFailPersister());
            using var logCapture = new DIGStopLogCapture("*");

            var run = RunAsync(service, CancellationToken.None);
            await awaiter.PauseStarted.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);

            Assert.Equal([queue.ThirdPartyIds[0]], myAdmin.Sent);
            var failed = Assert.Single(await queue.FailedAsync());
            Assert.Equal(queue.ThirdPartyIds[0], failed.ThirdPartyId);
            Assert.Equal($"[Source: Middleware] {OutcomeUnknownMessage} Recording that result then failed: [Source: Middleware] {FailingOnceFailPersister.FailureMessage}", failed.FailureReason);
            var queued = await queue.QueuedAsync();
            Assert.Equal(queue.ThirdPartyIds.Skip(1), queued.Select(row => row.ThirdPartyId));
            Assert.All(queued, AssertReleased);
            Assert.Contains(logCapture.Events, logEvent => logEvent.StartsWith($"Warn|Provisioning paused for 1 min: MyAdmin did not confirm whether it provisioned the device with ThirdPartyId '{queue.ThirdPartyIds[0]}'"));

            await StopAndAssertEndsCanceledAsync(run, adapterStopTokens);
            Assert.Single(myAdmin.Sent);
        }

        /// <summary>
        /// The adapter database becomes unavailable for about 3 seconds during a pause. The awaiter's wait ends early for it,
        /// and the service waits for the database to come back instead of going round its loop: only a handful of passes.
        /// </summary>
        [Theory(Timeout = 120000)]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task APauseEndedEarlyByALossOfConnectivity_WaitsForItsRestoration_WithoutSpinning(string provider)
        {
            var connectionString = DigConnectionStringOrSkip(provider);
            await using var queue = await ProvisioningQueue.CreateAsync(provider, connectionString, deviceCount: 3);
            var myAdmin = new MyAdminStandIn(device => Task.FromResult(OutcomeUnknown()));
            using var adapterStopTokens = new AdapterStopTokens();
            var stateMachine = new TestStateMachine();
            var awaiter = new RecordingAwaiter(new global::GeotabDIGAdapter.BackgroundServiceAwaiter<DeviceProvisioningService>(Mock.Of<DIGPrerequisiteServiceChecker>(), stateMachine));
            var service = CreateService(provider, connectionString, myAdmin, adapterStopTokens, awaiter, stateMachine);

            var run = RunAsync(service, CancellationToken.None);
            await awaiter.PauseStarted.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);

            stateMachine.SetReasonForTheTest(DIGStateReason.AdapterDatabaseNotAvailable, true);
            await Task.Delay(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            stateMachine.SetReasonForTheTest(DIGStateReason.AdapterDatabaseNotAvailable, false);

            // The service goes round its loop once the connectivity is back, and waits the pause again.
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
            while (awaiter.PauseWaits < 2 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), TestContext.Current.CancellationToken);
            }
            var pauseWaits = awaiter.PauseWaits;
            Assert.True(pauseWaits >= 2, $"The pause was waited {pauseWaits} time(s): the service did not go round its loop within 20 seconds of the connectivity coming back.");

            // And then goes on waiting it, without going round again.
            await Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            pauseWaits = awaiter.PauseWaits;
            Assert.True(pauseWaits <= 5, $"The pause was waited {pauseWaits} times: the service spun round its loop.");
            Assert.Single(myAdmin.Sent);

            await StopAndAssertEndsCanceledAsync(run, adapterStopTokens);
        }

        // What every fail row MyAdmin may have billed a device for says, which operators are told to look for.
        const string MayHaveBeenProvisionedPhrase = "MyAdmin may already have provisioned (and billed) this device";

        /// <summary>
        /// Through the real MyAdmin helper, MyAdmin answers the first of three devices with the MyAdminException it gives when
        /// its gateway fails ("Remote server encountered exception"), which isn't its verdict on the device, or with a failed
        /// result, which it returns when its gateway reports a failure: either way, after it has created the device. Its fail
        /// row says that MyAdmin may already have provisioned, and billed, it, with MyAdmin's answer (and the serial number a
        /// failed result carries); the batch stops, the other two are released unchanged and never sent, and the service
        /// pauses, as when no answer comes back.
        /// </summary>
        [Theory(Timeout = 120000)]
        [InlineData("PostgreSQL", false)]
        [InlineData("PostgreSQL", true)]
        [InlineData("SQLServer", false)]
        [InlineData("SQLServer", true)]
        public async Task ANonVerdictMyAdminAnswer_IsRecordedAsADeviceMyAdminMayHaveProvisioned_AndStopsTheBatch(string provider, bool failedResult)
        {
            var connectionString = DigConnectionStringOrSkip(provider);
            await using var queue = await ProvisioningQueue.CreateAsync(provider, connectionString, deviceCount: 3);
            using var myAdminServer = failedResult
                ? new MyAdminServerStandIn { Data = MyAdminServerStandIn.Behaviour.FailedResult, ErrorMessage = "Gateway could not provision the device" }
                : new MyAdminServerStandIn { Data = MyAdminServerStandIn.Behaviour.MyAdminError, ErrorType = "MyAdminException", ErrorMessage = "Remote server encountered exception" };
            var helper = await global::MyGeotabAPIAdapter.Tests.GeotabDIGAdapter.Core.MyAdminAPI.MyAdminAPIHelperSingleProvisioningTests.CreateAuthenticatedHelperAsync(myAdminServer);
            using var adapterStopTokens = new AdapterStopTokens();
            var awaiter = new RecordingAwaiter(new NoPrerequisiteAwaiter());
            var stateMachine = new TestStateMachine();
            var service = CreateService(provider, connectionString, null, adapterStopTokens, awaiter, stateMachine, myAdminHelper: helper);
            using var logCapture = new DIGStopLogCapture("*");

            var run = RunAsync(service, CancellationToken.None);
            var pause = await awaiter.PauseStarted.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);

            Assert.InRange(pause, FirstPause - TimeSpan.FromSeconds(5), FirstPause);
            Assert.Equal(1, myAdminServer.DataCount);
            var failed = Assert.Single(await queue.FailedAsync());
            Assert.Equal(queue.ThirdPartyIds[0], failed.ThirdPartyId);
            if (failedResult)
            {
                Assert.StartsWith($"[Source: MyAdminAPI] {MayHaveBeenProvisionedPhrase}: MyAdmin answered that provisioning it failed, after it had created the device: Gateway could not provision the device", failed.FailureReason);
                Assert.Contains($"Check MyAdmin for the device with serial number '{MyAdminServerStandIn.ProvisionedSerialNumber}', provisioned to its account (no ErpNo given) under product 1 since ", failed.FailureReason);
            }
            else
            {
                Assert.StartsWith($"[Source: Middleware] {MayHaveBeenProvisionedPhrase}: MyAdmin answered with an error that isn't its verdict on the request, and may have come after it created the device: ", failed.FailureReason);
                Assert.Contains("Remote server encountered exception", failed.FailureReason);
                Assert.Contains("Check MyAdmin for a device provisioned to its account (no ErpNo given) under product 1 since ", failed.FailureReason);
            }
            Assert.EndsWith($" before queueing ThirdPartyId '{queue.ThirdPartyIds[0]}' again.", failed.FailureReason);
            var queued = await queue.QueuedAsync();
            Assert.Equal(queue.ThirdPartyIds.Skip(1), queued.Select(row => row.ThirdPartyId));
            Assert.All(queued, row =>
            {
                AssertReleased(row);
                Assert.Equal(0, row.RetryCount);
            });
            Assert.Contains(logCapture.Events, logEvent => logEvent.StartsWith($"Warn|Provisioning paused for 1 min: MyAdmin did not confirm whether it provisioned the device with ThirdPartyId '{queue.ThirdPartyIds[0]}'") && logEvent.EndsWith("The other 2 claimed devices were released and will be provisioned after the pause."));

            await StopAndAssertEndsCanceledAsync(run, adapterStopTokens);
            Assert.Equal(1, myAdminServer.DataCount);
            Assert.Empty(stateMachine.HandledExceptions);
        }

        /// <summary>
        /// MyAdmin provisions the first of three devices and returns its serial number, and recording it fails with a database
        /// error that is neither a timeout nor one the transaction policy retries: MyAdmin has billed a device the adapter
        /// holds no record of. Its fail row says that MyAdmin may have provisioned it, with the serial number; the batch stops,
        /// the other two are released unchanged and never sent, and the service pauses.
        /// </summary>
        [Theory(Timeout = 120000)]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task AProvisionedDeviceWhoseRecordingFails_IsRecordedAsADeviceMyAdminMayHaveProvisioned_WithItsSerialNumber(string provider)
        {
            var connectionString = DigConnectionStringOrSkip(provider);
            await using var queue = await ProvisioningQueue.CreateAsync(provider, connectionString, deviceCount: 3);
            var myAdmin = new MyAdminStandIn(device => Task.FromResult(Success(device)));
            using var adapterStopTokens = new AdapterStopTokens();
            var awaiter = new RecordingAwaiter(new NoPrerequisiteAwaiter());
            var service = CreateService(provider, connectionString, myAdmin, adapterStopTokens, awaiter, new TestStateMachine(), provisionedDevicePersister: new FailingOnceProvisionedDevicePersister());
            using var logCapture = new DIGStopLogCapture("*");

            var run = RunAsync(service, CancellationToken.None);
            var pause = await awaiter.PauseStarted.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);

            var serialNumber = "G9" + queue.ThirdPartyIds[0][^4..];
            Assert.InRange(pause, FirstPause - TimeSpan.FromSeconds(5), FirstPause);
            Assert.Equal([queue.ThirdPartyIds[0]], myAdmin.Sent);
            var failed = Assert.Single(await queue.FailedAsync());
            Assert.Equal(queue.ThirdPartyIds[0], failed.ThirdPartyId);
            Assert.Equal($"[Source: Middleware] {MayHaveBeenProvisionedPhrase}: MyAdmin provisioned it, with serial number '{serialNumber}', and recording that in gda.ProvisionedDevices failed: {FailingOnceProvisionedDevicePersister.FailureMessage} Check MyAdmin for the device with serial number '{serialNumber}' before queueing ThirdPartyId '{queue.ThirdPartyIds[0]}' again.", failed.FailureReason);
            var queued = await queue.QueuedAsync();
            Assert.Equal(queue.ThirdPartyIds.Skip(1), queued.Select(row => row.ThirdPartyId));
            Assert.All(queued, AssertReleased);
            Assert.Contains(logCapture.Events, logEvent => logEvent.StartsWith($"Warn|Provisioning paused for 1 min: MyAdmin provisioned the device with ThirdPartyId '{queue.ThirdPartyIds[0]}' (serial number '{serialNumber}'), but recording it failed (see gda.Q_ProvisionDevicesFail).") && logEvent.EndsWith("The other 2 claimed devices were released and will be provisioned after the pause."));

            await StopAndAssertEndsCanceledAsync(run, adapterStopTokens);
            Assert.Single(myAdmin.Sent);
        }

        /// <summary>
        /// The ThirdPartyId already has a provisioned device, from an earlier provisioning, and was queued again: MyAdmin
        /// provisions a second device, whose recording breaks the unique index on the ThirdPartyId. The fail row says that
        /// MyAdmin may have provisioned the device, with the new serial number, so that the second device can be found.
        /// </summary>
        [Theory(Timeout = 120000)]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task ASecondDeviceForAThirdPartyIdAlreadyProvisioned_IsRecordedAsADeviceMyAdminMayHaveProvisioned_WithItsSerialNumber(string provider)
        {
            var connectionString = DigConnectionStringOrSkip(provider);
            await using var queue = await ProvisioningQueue.CreateAsync(provider, connectionString, deviceCount: 1);
            await queue.AddProvisionedDeviceAsync(queue.ThirdPartyIds[0], "G9EARLIER0001");
            var myAdmin = new MyAdminStandIn(device => Task.FromResult(Success(device)));
            using var adapterStopTokens = new AdapterStopTokens();
            var awaiter = new RecordingAwaiter(new NoPrerequisiteAwaiter());
            var service = CreateService(provider, connectionString, myAdmin, adapterStopTokens, awaiter, new TestStateMachine());

            var run = RunAsync(service, CancellationToken.None);
            await awaiter.PauseStarted.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);

            var serialNumber = "G9" + queue.ThirdPartyIds[0][^4..];
            Assert.Equal([queue.ThirdPartyIds[0]], myAdmin.Sent);
            var failed = Assert.Single(await queue.FailedAsync());
            Assert.StartsWith($"[Source: Middleware] {MayHaveBeenProvisionedPhrase}: MyAdmin provisioned it, with serial number '{serialNumber}', and recording that in gda.ProvisionedDevices failed: ", failed.FailureReason);
            Assert.EndsWith($" Check MyAdmin for the device with serial number '{serialNumber}' before queueing ThirdPartyId '{queue.ThirdPartyIds[0]}' again.", failed.FailureReason);
            Assert.Empty(await queue.QueuedAsync());
            // The earlier device's record is untouched.
            using var connection = OpenConnection(provider, connectionString);
            var recordedSerialNumbers = await connection.QueryAsync<string>(Sql(provider,
                @"SELECT ""GeotabSerialNumber"" FROM gda.""ProvisionedDevices"" WHERE ""ThirdPartyId"" = @ThirdPartyId;",
                "SELECT GeotabSerialNumber FROM [gda].[ProvisionedDevices] WHERE ThirdPartyId = @ThirdPartyId;"), new { ThirdPartyId = queue.ThirdPartyIds[0] });
            Assert.Equal(["G9EARLIER0001"], recordedSerialNumbers);

            await StopAndAssertEndsCanceledAsync(run, adapterStopTokens);
        }
    }
}
