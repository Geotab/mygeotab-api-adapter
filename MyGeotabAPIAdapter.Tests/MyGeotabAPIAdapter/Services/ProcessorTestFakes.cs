using Geotab.Checkmate.ObjectModel;
using Microsoft.Extensions.Hosting;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MyGeotabAPIAdapter.Tests
{
    // Stand-ins for the adapter's internal service dependencies, which Moq can't proxy (the adapter grants its internals to
    // this test assembly only). Each does the least a processor needs to run one iteration.

    /// <summary>
    /// An <see cref="IBackgroundServiceAwaiter{T}"/> that never waits, except for a delay.
    /// </summary>
    internal sealed class NoWaitAwaiter<T> : IBackgroundServiceAwaiter<T> where T : BackgroundService
    {
        public bool ServiceIsPausedForDatabaseMaintenance => false;
        public string ServiceName => typeof(T).Name;
        public Task WaitForConfiguredIntervalAsync(TimeSpan delayTimeSpan, DelayIntervalType intervalType, CancellationToken cancellationToken, Func<bool> endEarlyCondition = null, TimeSpan minimumDelayBeforeEndingEarly = default) => Task.CompletedTask;
        public Task<bool> WaitForConnectivityRestorationIfNeededAsync(CancellationToken cancellationToken) => Task.FromResult(false);
        // A real delay: the callers rely on its length.
        public Task WaitForDelayAsync(TimeSpan delay, string waitDescription, CancellationToken cancellationToken) => Task.Delay(delay, cancellationToken);
        public Task WaitAsPausedDuringDatabaseMaintenanceAsync(Func<Task> startWait, string waitDescription, CancellationToken cancellationToken) => startWait();
        // Runs the call and nothing else: no pause, no hold.
        public async Task<bool> WaitForMyGeotabCallAsync(Func<Task> call, CancellationToken cancellationToken, bool holdAfterFailure = false) { await call(); return false; }
        public Task<TResult> WaitForMyGeotabCallAsync<TResult>(Func<Task<TResult>> call, CancellationToken cancellationToken, bool holdAfterFailure = false) => call();
        public Task WaitForDatabaseMaintenanceCompletionIfNeededAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task WaitForPrerequisiteServicesIfNeededAsync(List<AdapterService> prerequisiteServices, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task WaitForPrerequisiteServiceToProcessEntitiesAsync(AdapterService prerequisiteService, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>
    /// An <see cref="IBackgroundServiceAwaiter{T}"/> that never waits (except for a delay), but counts the waits between
    /// iterations: at each it calls <see cref="OnWait"/> with the wait's number (from 1), and at the <see cref="StopAtWait"/>th
    /// it stops the run.
    /// With <see cref="RestoreConnectivityBeforeNextIteration"/> set (by <see cref="OnWait"/>, say), the next iteration
    /// starts as the first after a connectivity disruption. With <see cref="HoldAtWait"/> set, each wait waits for the task
    /// it returns instead: for a test that parks a started service's loop.
    /// </summary>
    internal sealed class CountingAwaiter<T>(CancellationTokenSource stoppingTokenSource, int stopAtWait) : IBackgroundServiceAwaiter<T> where T : BackgroundService
    {
        public Func<int, CancellationToken, Task> HoldAtWait { get; set; }
        public Action<int> OnWait { get; set; } = _ => { };
        public bool RestoreConnectivityBeforeNextIteration { get; set; }
        public int StopAtWait => stopAtWait;
        public int Waits { get; private set; }
        public bool ServiceIsPausedForDatabaseMaintenance => false;
        public string ServiceName => typeof(T).Name;

        public Task WaitForConfiguredIntervalAsync(TimeSpan delayTimeSpan, DelayIntervalType intervalType, CancellationToken cancellationToken, Func<bool> endEarlyCondition = null, TimeSpan minimumDelayBeforeEndingEarly = default)
        {
            Waits++;
            OnWait(Waits);
            var hold = HoldAtWait?.Invoke(Waits, cancellationToken);
            if (hold != null)
            {
                return hold;
            }
            return Waits >= stopAtWait ? stoppingTokenSource.CancelAsync() : Task.CompletedTask;
        }

        public Task<bool> WaitForConnectivityRestorationIfNeededAsync(CancellationToken cancellationToken)
        {
            var restored = RestoreConnectivityBeforeNextIteration;
            RestoreConnectivityBeforeNextIteration = false;
            return Task.FromResult(restored);
        }

        // A real delay: the callers rely on its length.
        public Task WaitForDelayAsync(TimeSpan delay, string waitDescription, CancellationToken cancellationToken) => Task.Delay(delay, cancellationToken);
        public Task WaitAsPausedDuringDatabaseMaintenanceAsync(Func<Task> startWait, string waitDescription, CancellationToken cancellationToken) => startWait();
        // Runs the call and nothing else: no pause, no hold.
        public async Task<bool> WaitForMyGeotabCallAsync(Func<Task> call, CancellationToken cancellationToken, bool holdAfterFailure = false) { await call(); return false; }
        public Task<TResult> WaitForMyGeotabCallAsync<TResult>(Func<Task<TResult>> call, CancellationToken cancellationToken, bool holdAfterFailure = false) => call();

        public Task WaitForDatabaseMaintenanceCompletionIfNeededAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task WaitForPrerequisiteServicesIfNeededAsync(List<AdapterService> prerequisiteServices, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task WaitForPrerequisiteServiceToProcessEntitiesAsync(AdapterService prerequisiteService, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>
    /// An <see cref="IStateMachine2{T}"/> that records the exceptions a service hands it and calls
    /// <see cref="OnException"/>, so that a test can end the service's loop on the first one.
    /// </summary>
    internal sealed class RecordingStateMachine : IStateMachine2<DbMyGeotabVersionInfo2>
    {
        readonly List<Exception> handledExceptions = new();
        readonly List<NLogLogLevelName> handledLogLevels = new();

        /// <summary>
        /// The exceptions handed to it so far, in order: a copy, since services that run at once may hand it more.
        /// </summary>
        public IReadOnlyList<Exception> HandledExceptions
        {
            get
            {
                lock (handledExceptions)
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
                lock (handledExceptions)
                {
                    return handledLogLevels.ToList();
                }
            }
        }

        public Action OnException { get; set; } = () => { };

        /// <summary>
        /// What <see cref="GetServicesNotYetPausedForDbMaintenance"/> returns: by default none, as if every service paused at once.
        /// </summary>
        public string ServicesNotYetPausedForDbMaintenance { get; set; } = string.Empty;

        public State CurrentState => State.Normal;
        public string Id => nameof(RecordingStateMachine);
        public IReadOnlyCollection<StateReason> GetActiveStateReasons() => Array.Empty<StateReason>();
        public string GetServicesNotYetPausedForDbMaintenance() => ServicesNotYetPausedForDbMaintenance;
        public string GetServicesNotYetRegistered() => string.Empty;
        public IReadOnlyDictionary<string, bool> GetServicePauseStatuses() => new Dictionary<string, bool>();

        public void HandleException(Exception exception, NLogLogLevelName logLevel)
        {
            lock (handledExceptions)
            {
                handledExceptions.Add(exception);
                handledLogLevels.Add(logLevel);
            }
            OnException();
        }

        public Task<bool> IsAdapterDatabaseAccessibleAsync(IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context) => Task.FromResult(true);
        public Task<bool> IsMyGeotabAccessibleAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public bool IsStateReasonActive(StateReason stateReason) => false;
        public void RegisterService(string serviceName, bool participateInDatabaseMaintenancePauses) { }
        readonly List<(StateReason StateReason, bool IsActive)> stateReasonChanges = new();

        /// <summary>
        /// The calls of <see cref="SetStateReason"/> so far, in order: a copy.
        /// </summary>
        public IReadOnlyList<(StateReason StateReason, bool IsActive)> StateReasonChanges
        {
            get
            {
                lock (stateReasonChanges)
                {
                    return stateReasonChanges.ToList();
                }
            }
        }

        public void SetStateReason(StateReason stateReason, bool isActive)
        {
            lock (stateReasonChanges)
            {
                stateReasonChanges.Add((stateReason, isActive));
            }
        }

        public void UpdateServicePauseStatus(string serviceName, bool isPaused) { }
    }

    /// <summary>
    /// An <see cref="IStateMachine2{T}"/> that passes every call through to <paramref name="inner"/> (the real state machine, in
    /// the tests that use it) except <see cref="HandleException"/>, which it only records. The real state machine ends the
    /// process at a fatal exception, which would end the test run with it; a test that lets a service's iteration run hands
    /// the service this instead, and asserts that nothing fatal was recorded.
    /// </summary>
    internal sealed class ExceptionRecordingStateMachine(IStateMachine2<DbMyGeotabVersionInfo2> inner) : IStateMachine2<DbMyGeotabVersionInfo2>
    {
        readonly List<(Exception Exception, NLogLogLevelName LogLevel)> handledExceptions = new();

        /// <summary>
        /// The exceptions handed to it so far, with their log levels, in order: a copy.
        /// </summary>
        public IReadOnlyList<(Exception Exception, NLogLogLevelName LogLevel)> HandledExceptions
        {
            get
            {
                lock (handledExceptions)
                {
                    return handledExceptions.ToList();
                }
            }
        }

        public State CurrentState => inner.CurrentState;
        public string Id => inner.Id;
        public IReadOnlyCollection<StateReason> GetActiveStateReasons() => inner.GetActiveStateReasons();
        public string GetServicesNotYetPausedForDbMaintenance() => inner.GetServicesNotYetPausedForDbMaintenance();
        public string GetServicesNotYetRegistered() => inner.GetServicesNotYetRegistered();
        public IReadOnlyDictionary<string, bool> GetServicePauseStatuses() => inner.GetServicePauseStatuses();

        public void HandleException(Exception exception, NLogLogLevelName logLevel)
        {
            lock (handledExceptions)
            {
                handledExceptions.Add((exception, logLevel));
            }
        }

        public Task<bool> IsAdapterDatabaseAccessibleAsync(IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context) => inner.IsAdapterDatabaseAccessibleAsync(context);
        public Task<bool> IsMyGeotabAccessibleAsync(CancellationToken cancellationToken = default) => inner.IsMyGeotabAccessibleAsync(cancellationToken);
        public bool IsStateReasonActive(StateReason stateReason) => inner.IsStateReasonActive(stateReason);
        public void RegisterService(string serviceName, bool participateInDatabaseMaintenancePauses) => inner.RegisterService(serviceName, participateInDatabaseMaintenancePauses);
        public void SetStateReason(StateReason stateReason, bool isActive) => inner.SetStateReason(stateReason, isActive);
        public void UpdateServicePauseStatus(string serviceName, bool isPaused) => inner.UpdateServicePauseStatus(serviceName, isPaused);
    }

    /// <summary>
    /// An initialized <see cref="IGenericGeotabObjectFeeder{T}"/> whose every batch returns <see cref="Batch"/> and reaches
    /// <see cref="LastFeedVersion"/>.
    /// </summary>
    internal sealed class FixedBatchFeeder<T> : IGenericGeotabObjectFeeder<T> where T : class, IEntity
    {
        public List<T> Batch { get; set; } = new();
        public AdapterService AdapterServiceType { get; set; }
        public FeedStartOption ConfiguredFeedStartOption => FeedStartOption.CurrentTime;
        public bool FeedCurrent => false;
        public int FeedPollingIntervalSeconds => 0;
        public ConcurrentDictionary<Id, T> FeedResultData { get; } = new();
        public int FeedResultsLimit => 5000;
        public FeedStartOption FeedStartOption => FeedStartOption.CurrentTime;
        public DateTime FeedStartTimeUtc => DateTime.UtcNow;
        public string Id => nameof(FixedBatchFeeder<T>);
        public bool IsInitialized => true;
        public DateTime LastFeedRetrievalTimeUtc { get; set; } = DateTime.UtcNow;
        public long? LastFeedVersion { get; set; }
        public Task GetFeedDataBatchAsync(CancellationTokenSource cancellationTokenSource) => Task.CompletedTask;
        public List<T> GetFeedResultDataValuesList() => Batch.ToList();
        public Task InitializeAsync(CancellationTokenSource cancellationTokenSource, int feedPollingIntervalSeconds, int feedResultsLimit, long? lastFeedVersion) => Task.CompletedTask;
        public void Rollback(long? lastProcessedFeedVersion) => LastFeedVersion = lastProcessedFeedVersion;
    }

    /// <summary>
    /// An <see cref="IGeotabDeviceFilterer"/> that keeps every entity, or none.
    /// </summary>
    internal sealed class FixedDeviceFilterer(bool keepAll) : IGeotabDeviceFilterer
    {
        public string Id => nameof(FixedDeviceFilterer);
        public Task<List<T>> ApplyDeviceFilterAsync<T>(CancellationTokenSource cancellationTokenSource, List<T> entitiesToBeFiltered) where T : Entity
            => Task.FromResult(keepAll ? entitiesToBeFiltered.ToList() : new List<T>());
    }

    /// <summary>
    /// An <see cref="IGeotabDeviceFilterer"/> that keeps every entity, except that its <c>failAtCall</c>th call (from 1)
    /// throws <c>failure</c> instead: as the real filterer's first-time initialisation does when MyGeotab can't be reached.
    /// </summary>
    internal sealed class FailingOnceDeviceFilterer(int failAtCall, Exception failure) : IGeotabDeviceFilterer
    {
        public int Calls { get; private set; }
        public string Id => nameof(FailingOnceDeviceFilterer);

        public Task<List<T>> ApplyDeviceFilterAsync<T>(CancellationTokenSource cancellationTokenSource, List<T> entitiesToBeFiltered) where T : Entity
        {
            Calls++;
            return Calls == failAtCall ? Task.FromException<List<T>>(failure) : Task.FromResult(entitiesToBeFiltered.ToList());
        }
    }

    /// <summary>
    /// An <see cref="IGeotabDiagnosticFilterer"/> that keeps every entity, except that its <c>failAtCall</c>th call (from 1)
    /// throws <c>failure</c> instead: as the real filterer's first-time initialisation does when MyGeotab can't be reached.
    /// </summary>
    internal sealed class FailingOnceDiagnosticFilterer(int failAtCall, Exception failure) : IGeotabDiagnosticFilterer
    {
        public int Calls { get; private set; }
        public string Id => nameof(FailingOnceDiagnosticFilterer);

        public Task<List<T>> ApplyDiagnosticFilterAsync<T>(CancellationTokenSource cancellationTokenSource, List<T> entitiesToBeFiltered) where T : Entity
        {
            Calls++;
            return Calls == failAtCall ? Task.FromException<List<T>>(failure) : Task.FromResult(entitiesToBeFiltered.ToList());
        }
    }

    /// <summary>
    /// An <see cref="IUnknownDiagnosticIdTracker"/> that records each registration, as the list of diagnostic Id strings
    /// registered in one call, in order.
    /// </summary>
    internal sealed class RecordingUnknownDiagnosticIdTracker : IUnknownDiagnosticIdTracker
    {
        public List<List<string>> Registrations { get; } = new();
        public bool HasUnknownDiagnosticIdStrings => Registrations.Count != 0;
        public IReadOnlyCollection<string> ConsumeUnknownDiagnosticIdStrings() => Registrations.SelectMany(registration => registration).Distinct().ToList();
        public void RegisterUnknownDiagnosticIdStrings(IEnumerable<string> diagnosticIdStrings) => Registrations.Add(diagnosticIdStrings.ToList());
    }

    /// <summary>
    /// An <see cref="IMinimumIntervalSampler{T}"/> that keeps every entity.
    /// </summary>
    internal sealed class KeepAllSampler<T> : IMinimumIntervalSampler<T> where T : Entity
    {
        public string Id => nameof(KeepAllSampler<T>);
        public Task<List<T>> ApplyMinimumIntervalAsync(CancellationTokenSource cancellationTokenSource, List<T> entitiesToBeFiltered) => Task.FromResult(entitiesToBeFiltered.ToList());
    }

    /// <summary>
    /// An initialized <see cref="IGenericGeotabObjectFeeder{T}"/> over a simulated MyGeotab feed, for tests that follow a
    /// feed over several iterations. Each batch returns the records added at a version after <see cref="LastFeedVersion"/>
    /// and moves <see cref="LastFeedVersion"/> to the newest version it returned; <see cref="Rollback"/> moves it back, as
    /// the real feeder does, so that the next batch returns those records again. With <see cref="BatchSize"/> set, a batch
    /// returns at most that many records, whole versions at a time (at least one version), as the real feed returns at most
    /// its results limit and ends each batch at a version; the feed is current once no record after
    /// <see cref="LastFeedVersion"/> is left, and the service then waits before its next iteration.
    /// </summary>
    internal sealed class VersionedFeedFeeder<T> : IGenericGeotabObjectFeeder<T> where T : class, IEntity
    {
        readonly List<(long Version, T Entity)> feed = new();

        /// <summary>
        /// The most records a batch returns, or <c>null</c> for no limit.
        /// </summary>
        public int? BatchSize { get; set; }

        /// <summary>
        /// Adds <paramref name="entities"/> to the feed at <paramref name="version"/>.
        /// </summary>
        public void Add(long version, params T[] entities)
        {
            foreach (var entity in entities)
            {
                feed.Add((version, entity));
            }
        }

        /// <summary>
        /// The number of batches fetched so far.
        /// </summary>
        public int BatchesFetched { get; private set; }

        /// <summary>
        /// The feed versions passed to <see cref="Rollback"/>, in order.
        /// </summary>
        public List<long?> Rollbacks { get; } = new();

        /// <summary>
        /// The batches fetched and the rollbacks, in order: each batch as "GetFeed", each rollback as "Rollback(&lt;version&gt;)".
        /// </summary>
        public List<string> Calls { get; } = new();

        public AdapterService AdapterServiceType { get; set; }
        public FeedStartOption ConfiguredFeedStartOption => FeedStartOption.FeedVersion;
        public bool FeedCurrent => feed.Any(record => record.Version > (LastFeedVersion ?? 0)) == false;
        public int FeedPollingIntervalSeconds => 0;
        public ConcurrentDictionary<Id, T> FeedResultData { get; } = new();
        public int FeedResultsLimit => 50000;
        public FeedStartOption FeedStartOption => FeedStartOption.FeedVersion;
        public DateTime FeedStartTimeUtc => DateTime.MinValue;
        public string Id => nameof(VersionedFeedFeeder<T>);
        public bool IsInitialized => true;
        public DateTime LastFeedRetrievalTimeUtc { get; set; }
        public long? LastFeedVersion { get; set; }

        public Task GetFeedDataBatchAsync(CancellationTokenSource cancellationTokenSource)
        {
            BatchesFetched++;
            Calls.Add("GetFeed");
            FeedResultData.Clear();
            var fromVersion = LastFeedVersion ?? 0;
            var returned = 0;
            foreach (var version in feed.Where(record => record.Version > fromVersion).Select(record => record.Version).Distinct().Order())
            {
                var entities = feed.Where(record => record.Version == version).Select(record => record.Entity).ToList();
                if (returned != 0 && BatchSize != null && returned + entities.Count > BatchSize)
                {
                    break;
                }
                foreach (var entity in entities)
                {
                    FeedResultData[entity.Id] = entity;
                }
                returned += entities.Count;
                LastFeedVersion = version;
            }
            LastFeedRetrievalTimeUtc = DateTime.UtcNow;
            return Task.CompletedTask;
        }

        public List<T> GetFeedResultDataValuesList() => FeedResultData.Values.ToList();
        public Task InitializeAsync(CancellationTokenSource cancellationTokenSource, int feedPollingIntervalSeconds, int feedResultsLimit, long? lastFeedVersion) => Task.CompletedTask;

        public void Rollback(long? lastProcessedFeedVersion)
        {
            Rollbacks.Add(lastProcessedFeedVersion);
            Calls.Add($"Rollback({lastProcessedFeedVersion})");
            LastFeedVersion = lastProcessedFeedVersion ?? 0;
            LastFeedRetrievalTimeUtc = DateTime.MinValue;
        }
    }
}
