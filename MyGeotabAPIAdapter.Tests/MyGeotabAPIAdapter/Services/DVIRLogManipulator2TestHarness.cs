using Geotab.Checkmate.ObjectModel;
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
using MyGeotabAPIAdapter.Models;
using MyGeotabAPIAdapter.MyGeotabAPI;
using MyGeotabAPIAdapter.Services;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Tests
{
    // Stand-ins shared by the tests of DVIRLogManipulator2 (DVIRLogManipulator2StopTests, DVIRLogManipulator2ConnectivityTests and DVIRLogManipulator2MaintenancePauseTests).

    /// <summary>
    /// Stop signals whose stop and grace period end when a test says.
    /// </summary>
    internal sealed class ControllableAdapterStopTokens : IAdapterStopTokens, IDisposable
    {
        readonly CancellationTokenSource stoppingTokenSource = new();
        readonly CancellationTokenSource graceTokenSource = new();

        public CancellationToken Stopping => stoppingTokenSource.Token;
        public CancellationToken Grace => graceTokenSource.Token;
        public void SignalStop() => stoppingTokenSource.Cancel();
        public void EndGracePeriod() => graceTokenSource.Cancel();

        public void Dispose()
        {
            stoppingTokenSource.Dispose();
            graceTokenSource.Dispose();
        }
    }

    /// <summary>
    /// A <see cref="DVIRLogManipulator2"/> whose MyGeotab finds every update's DVIRLog and DVIRDefect after <see cref="OnGet"/>
    /// and applies each update after <see cref="OnSet"/> and <see cref="OnSetFor"/>, and whose adapter database deletes a
    /// record after <see cref="OnDelete"/>, given the delete's command token source. <see cref="Writes"/>,
    /// <see cref="Deletes"/> and <see cref="Failures"/> record the ids of the updates written to MyGeotab and of the records
    /// deleted, and one entry per update recorded as failed; <see cref="FailureReasons"/> holds each failure record's reason.
    /// <see cref="OnGetResult"/> may change each DVIRLog MyGeotab returns, as a change made in MyGeotab would, and
    /// <see cref="WrittenLogs"/> holds each DVIRLog written. <see cref="Events"/> records, in order, each MyGeotab call ("Get:&lt;id&gt;", "Set:&lt;id&gt;", with ":fail" when it
    /// throws) and each wait of the service's awaiter, <see cref="Awaiter"/> ("ConnectivityWait", "Wait:&lt;seconds&gt;s").
    /// The queue holds the records not yet deleted: a failure record's write deletes the record too.
    /// </summary>
    internal sealed class DVIRLogManipulator2Harness
    {
        static readonly Guid DefectId = Guid.NewGuid();
        readonly DVIRLogManipulator2 manipulator;
        readonly ConcurrentQueue<long> writes = new();
        readonly ConcurrentQueue<DVIRLog> writtenLogs = new();
        readonly ConcurrentQueue<long> deletes = new();
        readonly ConcurrentQueue<long> failures = new();
        readonly ConcurrentQueue<string> failureReasons = new();
        readonly ConcurrentQueue<string> events = new();
        int queueReads;

        /// <summary>
        /// Creates the harness.
        /// </summary>
        /// <param name="innerAwaiter">The awaiter whose waits <see cref="Awaiter"/> passes on, once it has recorded them; none, so that no wait waits.</param>
        /// <param name="stateMachine">The state machine the service hands its exceptions to; a new <see cref="RecordingStateMachine"/> by default.</param>
        /// <param name="intervalSeconds">The service's configured interval.</param>
        /// <param name="myGeotabAPIHelper">The MyGeotab API helper the service calls, instead of the harness's own stand-in, whose hooks and records it then bypasses.</param>
        public DVIRLogManipulator2Harness(IBackgroundServiceAwaiter<DVIRLogManipulator2> innerAwaiter = null, IStateMachine2<DbMyGeotabVersionInfo2> stateMachine = null, int intervalSeconds = 0, IMyGeotabAPIHelper myGeotabAPIHelper = null)
        {
            var myGeotabAPIHelperStandIn = new Mock<IMyGeotabAPIHelper>();
            myGeotabAPIHelperStandIn
                .Setup(helper => helper.GetAsync<DVIRLog>(It.IsAny<Search>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .Returns(async (Search search, int _, CancellationToken _) =>
                {
                    var dvirLogId = ((DVIRLogSearch)search).Id;
                    var id = Records.Single(record => Id.Create(record.DVIRLogId) == dvirLogId).id;
                    try
                    {
                        await OnGet(id);
                    }
                    catch
                    {
                        events.Enqueue($"Get:{id}:fail");
                        throw;
                    }
                    events.Enqueue($"Get:{id}");
                    var dvirLog = new DVIRLog { Id = dvirLogId, DVIRDefects = new List<DVIRDefect> { new() { Id = Id.Create(DefectId) } } };
                    OnGetResult(id, dvirLog);
                    return new List<DVIRLog> { dvirLog };
                });
            myGeotabAPIHelperStandIn
                .Setup(helper => helper.SetAsync(It.IsAny<DVIRLog>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .Returns(async (DVIRLog dvirLog, int _, CancellationToken _) =>
                {
                    var id = Records.Single(record => Id.Create(record.DVIRLogId) == dvirLog.Id).id;
                    try
                    {
                        await OnSet();
                        await OnSetFor(id);
                    }
                    catch
                    {
                        events.Enqueue($"Set:{id}:fail");
                        throw;
                    }
                    writes.Enqueue(id);
                    writtenLogs.Enqueue(dvirLog);
                    events.Enqueue($"Set:{id}");
                });

            var updatePersister = new Mock<IGenericEntityPersister<DbUpdDVIRDefectUpdate2>>();
            updatePersister
                .Setup(persister => persister.PersistEntitiesToDatabaseAsync(It.IsAny<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>(),
                    It.IsAny<IEnumerable<DbUpdDVIRDefectUpdate2>>(), It.IsAny<CancellationTokenSource>(), It.IsAny<Logging.LogLevel>(), It.IsAny<bool>(), It.IsAny<bool>()))
                .Returns(async (IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> _, IEnumerable<DbUpdDVIRDefectUpdate2> entities,
                    CancellationTokenSource commandTokenSource, Logging.LogLevel _, bool _, bool _) =>
                {
                    await OnDelete(commandTokenSource);
                    foreach (var entity in entities)
                    {
                        deletes.Enqueue(entity.id);
                    }
                });

            var failurePersister = new Mock<IGenericEntityPersister<DbFailDVIRDefectUpdateFailure2>>();
            failurePersister
                .Setup(persister => persister.PersistEntitiesToDatabaseAsync(It.IsAny<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>(),
                    It.IsAny<IEnumerable<DbFailDVIRDefectUpdateFailure2>>(), It.IsAny<CancellationTokenSource>(), It.IsAny<Logging.LogLevel>(), It.IsAny<bool>(), It.IsAny<bool>()))
                .Returns(() =>
                {
                    failures.Enqueue(0);
                    return Task.CompletedTask;
                });

            var failureMapper = new Mock<IDbUpdDVIRDefectUpdate2DbFailDVIRDefectUpdateFailure2EntityMapper>();
            failureMapper
                .Setup(mapper => mapper.CreateEntity(It.IsAny<DbUpdDVIRDefectUpdate2>(), It.IsAny<string>()))
                .Returns((DbUpdDVIRDefectUpdate2 _, string failureReason) =>
                {
                    failureReasons.Enqueue(failureReason);
                    return new DbFailDVIRDefectUpdateFailure2();
                });

            Awaiter = new DVIRLogManipulator2RecordingAwaiter(events.Enqueue, innerAwaiter);
            StateMachine = stateMachine ?? new RecordingStateMachine();
            // The real MyGeotab API helper refuses a timeout under 30 seconds.
            var configuration = Mock.Of<IAdapterConfiguration>(adapterConfiguration => adapterConfiguration.DVIRLogManipulatorIntervalSeconds == intervalSeconds && adapterConfiguration.TimeoutSecondsForMyGeotabTasks == 30);
            manipulator = new DVIRLogManipulator2(configuration, Mock.Of<IAdapterEnvironment<DbOServiceTracking2>>(), Awaiter,
                failureMapper.Object, new ExceptionHelper(), failurePersister.Object, updatePersister.Object,
                myGeotabAPIHelper ?? myGeotabAPIHelperStandIn.Object, Mock.Of<IServiceTracker<DbOServiceTracking2>>(), StateMachine,
                ApiServiceStopTests.CreateAdapterContext(DataAccessProviderType.PostgreSQL).Object, AdapterStopTokens);
        }

        public ControllableAdapterStopTokens AdapterStopTokens { get; } = new();
        public DVIRLogManipulator2RecordingAwaiter Awaiter { get; }

        /// <summary>
        /// The service under test.
        /// </summary>
        public DVIRLogManipulator2 Manipulator => manipulator;
        public IStateMachine2<DbMyGeotabVersionInfo2> StateMachine { get; }
        public Func<long, Task> OnGet { get; set; } = _ => Task.CompletedTask;
        public Action<long, DVIRLog> OnGetResult { get; set; } = (_, _) => { };
        public Func<Task> OnSet { get; set; } = () => Task.CompletedTask;
        public Func<long, Task> OnSetFor { get; set; } = _ => Task.CompletedTask;
        public Func<CancellationTokenSource, Task> OnDelete { get; set; } = _ => Task.CompletedTask;
        public List<DbUpdDVIRDefectUpdate2> Records { get; } = new();
        public IReadOnlyList<long> Writes => writes.ToList();
        public IReadOnlyList<DVIRLog> WrittenLogs => writtenLogs.ToList();
        public IReadOnlyList<long> Deletes => deletes.ToList();
        public IReadOnlyList<long> Failures => failures.ToList();
        public IReadOnlyList<string> FailureReasons => failureReasons.ToList();
        public IReadOnlyList<string> Events => events.ToList();

        /// <summary>
        /// The number of times the service has read its queue (through <see cref="StartExecuteAsync"/>).
        /// </summary>
        public int QueueReads => Volatile.Read(ref queueReads);

        /// <summary>
        /// The records not yet deleted, in order.
        /// </summary>
        public List<DbUpdDVIRDefectUpdate2> QueuedRecords()
        {
            var deleted = deletes.ToHashSet();
            return Records.Where(record => !deleted.Contains(record.id)).ToList();
        }

        /// <summary>
        /// Queues <paramref name="count"/> remark updates, numbered on from the last. Without <paramref name="withData"/>, the
        /// updates hold neither a remark nor a repair status, so they fail validation before any MyGeotab write.
        /// </summary>
        public void AddRecords(int count, bool withData = true)
        {
            var firstId = Records.Count + 1L;
            for (var id = firstId; id < firstId + count; id++)
            {
                Records.Add(withData
                    ? new DbUpdDVIRDefectUpdate2 { id = id, DVIRLogId = Guid.NewGuid(), DVIRDefectId = DefectId, Remark = $"Remark {id}", RemarkDateTimeUtc = DateTime.UtcNow, RemarkUserId = 1 }
                    : new DbUpdDVIRDefectUpdate2 { id = id, DVIRLogId = Guid.NewGuid(), DVIRDefectId = DefectId });
            }
        }

        /// <summary>
        /// Processes a batch of <paramref name="count"/> queued remark updates, numbered from 1, as an iteration does, with
        /// the adapter's stop token as the service's stop token. Without <paramref name="withData"/>, the updates hold neither
        /// a remark nor a repair status, so they fail validation before any MyGeotab write. Returns the batch's result.
        /// </summary>
        public Task<BatchProcessingResult> ProcessBatchAsync(int count, bool withData = true)
        {
            AddRecords(count, withData);
            return ReprocessBatchAsync();
        }

        /// <summary>
        /// Processes a batch of the records still queued, as an iteration does, with the adapter's stop token as the service's
        /// stop token. Returns the batch's result.
        /// </summary>
        public Task<BatchProcessingResult> ReprocessBatchAsync()
        {
            var processBatch = typeof(DVIRLogManipulator2).GetMethod("ProcessDbUpdDVIRDefectUpdate2BatchAsync", BindingFlags.Instance | BindingFlags.NonPublic);
            return (Task<BatchProcessingResult>)processBatch.Invoke(manipulator, new object[] { QueuedRecords(), CancellationToken.None, AdapterStopTokens.Stopping });
        }

        /// <summary>
        /// Starts the service's loop with the host's <paramref name="stoppingToken"/>, over a queue that returns the records
        /// still queued at each read, and returns its task, which ends as the loop's does. A test ends the loop by cancelling
        /// the token, say at a wait of <see cref="Awaiter"/>, or by the adapter's stop signal.
        /// </summary>
        public Task StartExecuteAsync(CancellationToken stoppingToken)
        {
            var queue = new Mock<IBaseRepository<DbUpdDVIRDefectUpdate2>>();
            queue
                .Setup(repository => repository.GetAllAsync(It.IsAny<CancellationTokenSource>(), It.IsAny<int?>(), It.IsAny<DateTime?>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<IDatabaseUnitOfWorkContext>()))
                .Returns(() =>
                {
                    Interlocked.Increment(ref queueReads);
                    return Task.FromResult<IEnumerable<DbUpdDVIRDefectUpdate2>>(QueuedRecords());
                });
            ApiServiceStopTests.SetField(manipulator, "dbUpdDVIRDefectUpdate2Repo", queue.Object);
            // On a thread of its own: with stand-ins that complete at once, a loop that never waits never yields either.
            return Task.Run(() => ApiServiceStopTests.StartExecuteAsync(manipulator, stoppingToken));
        }
    }

    /// <summary>
    /// An <see cref="IBackgroundServiceAwaiter{T}"/> for <see cref="DVIRLogManipulator2"/> that records its connectivity
    /// waits ("ConnectivityWait") and its interval waits ("Wait:&lt;seconds&gt;s", with the wait's length), calls
    /// <see cref="OnWait"/> at each interval wait with the wait's number (from 1) and length, and then passes each wait on to
    /// the inner awaiter, if any; without one, no wait waits, except a delay.
    /// </summary>
    internal sealed class DVIRLogManipulator2RecordingAwaiter(Action<string> recordEvent, IBackgroundServiceAwaiter<DVIRLogManipulator2> inner) : IBackgroundServiceAwaiter<DVIRLogManipulator2>
    {
        int waits;

        public Func<int, TimeSpan, Task> OnWait { get; set; } = (_, _) => Task.CompletedTask;
        public bool ServiceIsPausedForDatabaseMaintenance => inner?.ServiceIsPausedForDatabaseMaintenance ?? false;
        public string ServiceName => nameof(DVIRLogManipulator2);

        public async Task WaitForConfiguredIntervalAsync(TimeSpan delayTimeSpan, DelayIntervalType intervalType, CancellationToken cancellationToken, Func<bool> endEarlyCondition = null, TimeSpan minimumDelayBeforeEndingEarly = default)
        {
            var wait = Interlocked.Increment(ref waits);
            recordEvent($"Wait:{delayTimeSpan.TotalSeconds:0}s");
            await OnWait(wait, delayTimeSpan);
            if (inner != null)
            {
                await inner.WaitForConfiguredIntervalAsync(delayTimeSpan, intervalType, cancellationToken, endEarlyCondition, minimumDelayBeforeEndingEarly);
            }
        }

        public async Task<bool> WaitForConnectivityRestorationIfNeededAsync(CancellationToken cancellationToken)
        {
            recordEvent("ConnectivityWait");
            return inner != null && await inner.WaitForConnectivityRestorationIfNeededAsync(cancellationToken);
        }

        // A real delay without an inner awaiter: the callers rely on its length.
        public Task WaitForDelayAsync(TimeSpan delay, string waitDescription, CancellationToken cancellationToken) => inner?.WaitForDelayAsync(delay, waitDescription, cancellationToken) ?? Task.Delay(delay, cancellationToken);
        public Task WaitAsPausedDuringDatabaseMaintenanceAsync(Func<Task> startWait, string waitDescription, CancellationToken cancellationToken) => inner?.WaitAsPausedDuringDatabaseMaintenanceAsync(startWait, waitDescription, cancellationToken) ?? startWait();

        // Through the inner awaiter, if any, so that a test with a real one runs the real pause and hold; without one, the
        // call runs and nothing else.
        public async Task<bool> WaitForMyGeotabCallAsync(Func<Task> call, CancellationToken cancellationToken, bool holdAfterFailure = false)
        {
            if (inner != null)
            {
                return await inner.WaitForMyGeotabCallAsync(call, cancellationToken, holdAfterFailure);
            }
            await call();
            return false;
        }

        public Task<TResult> WaitForMyGeotabCallAsync<TResult>(Func<Task<TResult>> call, CancellationToken cancellationToken, bool holdAfterFailure = false) => inner?.WaitForMyGeotabCallAsync(call, cancellationToken, holdAfterFailure) ?? call();

        public Task WaitForDatabaseMaintenanceCompletionIfNeededAsync(CancellationToken cancellationToken) => inner?.WaitForDatabaseMaintenanceCompletionIfNeededAsync(cancellationToken) ?? Task.CompletedTask;
        public Task WaitForPrerequisiteServicesIfNeededAsync(List<AdapterService> prerequisiteServices, CancellationToken cancellationToken) => inner?.WaitForPrerequisiteServicesIfNeededAsync(prerequisiteServices, cancellationToken) ?? Task.CompletedTask;
        public Task WaitForPrerequisiteServiceToProcessEntitiesAsync(AdapterService prerequisiteService, CancellationToken cancellationToken) => inner?.WaitForPrerequisiteServiceToProcessEntitiesAsync(prerequisiteService, cancellationToken) ?? Task.CompletedTask;
    }

    /// <summary>
    /// An <see cref="IStateMachine2{T}"/> whose state follows its active state reasons, as the adapter's does: Waiting while
    /// any is active, Normal otherwise. It records the exceptions a service hands it; with
    /// <see cref="LoseMyGeotabOnConnectionException"/> set, a <see cref="MyGeotabConnectionException"/> makes
    /// <see cref="StateReason.MyGeotabNotAvailable"/> active, as the adapter's does, until a test restores it.
    /// </summary>
    internal sealed class ConnectivityStateMachine : IStateMachine2<DbMyGeotabVersionInfo2>
    {
        readonly object sync = new();
        readonly HashSet<StateReason> activeStateReasons = new();
        readonly List<Exception> handledExceptions = new();
        readonly List<NLogLogLevelName> handledLogLevels = new();

        public bool LoseMyGeotabOnConnectionException { get; set; }

        /// <summary>
        /// The exceptions handed to it so far, in order: a copy.
        /// </summary>
        public IReadOnlyList<Exception> HandledExceptions
        {
            get
            {
                lock (sync)
                {
                    return handledExceptions.ToList();
                }
            }
        }

        /// <summary>
        /// The log levels the exceptions in <see cref="HandledExceptions"/> were handed to it with, in the same order: a copy.
        /// </summary>
        public IReadOnlyList<NLogLogLevelName> HandledLogLevels
        {
            get
            {
                lock (sync)
                {
                    return handledLogLevels.ToList();
                }
            }
        }

        public State CurrentState
        {
            get
            {
                lock (sync)
                {
                    return activeStateReasons.Count == 0 ? State.Normal : State.Waiting;
                }
            }
        }

        public string Id => nameof(ConnectivityStateMachine);

        public IReadOnlyCollection<StateReason> GetActiveStateReasons()
        {
            lock (sync)
            {
                return activeStateReasons.ToList();
            }
        }

        public string GetServicesNotYetPausedForDbMaintenance() => string.Empty;
        public string GetServicesNotYetRegistered() => string.Empty;
        public IReadOnlyDictionary<string, bool> GetServicePauseStatuses() => new Dictionary<string, bool>();

        public void HandleException(Exception exception, NLogLogLevelName logLevel)
        {
            lock (sync)
            {
                handledExceptions.Add(exception);
                handledLogLevels.Add(logLevel);
                if (exception is MyGeotabConnectionException && LoseMyGeotabOnConnectionException)
                {
                    activeStateReasons.Add(StateReason.MyGeotabNotAvailable);
                }
            }
        }

        public Task<bool> IsAdapterDatabaseAccessibleAsync(IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context) => Task.FromResult(true);
        public Task<bool> IsMyGeotabAccessibleAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

        public bool IsStateReasonActive(StateReason stateReason)
        {
            lock (sync)
            {
                return activeStateReasons.Contains(stateReason);
            }
        }

        public void RegisterService(string serviceName, bool participateInDatabaseMaintenancePauses) { }

        public void SetStateReason(StateReason stateReason, bool isActive)
        {
            lock (sync)
            {
                if (isActive)
                {
                    activeStateReasons.Add(stateReason);
                }
                else
                {
                    activeStateReasons.Remove(stateReason);
                }
            }
        }

        public void UpdateServicePauseStatus(string serviceName, bool isPaused) { }
    }
}
