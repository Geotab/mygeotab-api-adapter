namespace GeotabDIGAdapter
{
    /// <summary>
    /// Interface for a class that handles waiting for various reasons on behalf of a <see cref="BackgroundService"/>.
    /// </summary>
    /// <typeparam name="T">The <see cref="BackgroundService"/> represented by this <see cref="IBackgroundServiceAwaiter{T}"/> implementation.</typeparam>
    public interface IBackgroundServiceAwaiter<T> where T : BackgroundService
    {
        /// <summary>
        /// Indicates whether the service is paused for database maintenance.
        /// </summary>
        bool ServiceIsPausedForDatabaseMaintenance { get; }

        /// <summary>
        /// The name of the service.
        /// </summary>
        string ServiceName { get; }

        /// <summary>
        /// Adds a delay equivalent to the <paramref name="delayTimeSpan"/>. The delay will be interrupted if StateMachine State changes to <see cref="State.Waiting"/> for any reason or if cancellation is requested.
        /// </summary>
        /// <param name="delayTimeSpan">The <see cref="TimeSpan"/> representing the delay interval.</param>
        /// <param name="intervalType">The <see cref="DelayIntervalType"/> for use in log messages.</param>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
        /// <returns></returns>
        Task WaitForConfiguredIntervalAsync(TimeSpan delayTimeSpan, DelayIntervalType intervalType, CancellationToken cancellationToken);

        /// <summary>
        /// Waits for the restoration of connectivity to external APIs (DIG, MyAdmin) or to the adapter database if connectivity to any is lost, effectively pausing the subject service, <typeparamref name="T"/>.
        /// </summary>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
        /// <returns><c>true</c> if wait was needed; otherwise, <c>false</c></returns>
        Task<bool> WaitForConnectivityRestorationIfNeededAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Waits for the completion of database maintenance (if underway), effectively pausing the subject service, <typeparamref name="T"/>.
        /// </summary>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
        Task WaitForDatabaseMaintenanceCompletionIfNeededAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Runs a call to MyAdmin and returns its result. During the call, the subject service, <typeparamref name="T"/>, writes to the adapter database only through <see cref="WriteDuringMyAdminCallAsync"/>, and starts no read from it. The MyAdmin API helper retries a call that fails in most ways for as long as that goes on.
        /// If the call lasts more than about a second, the subject service counts as paused for database maintenance (and <see cref="ServiceIsPausedForDatabaseMaintenance"/> is <c>true</c>) whenever maintenance is in progress while it goes on and no write through <see cref="WriteDuringMyAdminCallAsync"/> is in progress; if it did, and maintenance is still in progress when the call returns, this method returns only once maintenance ends.
        /// A service runs one call at a time through this method: a second call started while one is running throws an <see cref="InvalidOperationException"/>.
        /// </summary>
        /// <typeparam name="TResult">The type of the call's result.</typeparam>
        /// <param name="call">Starts the call. The call should observe the <paramref name="cancellationToken"/>.</param>
        /// <param name="cancellationToken">The stop token. A stop ends any hold for maintenance after the call with an <see cref="OperationCanceledException"/>; the call itself is awaited, since the MyAdmin API helper's calls take the stop token themselves.</param>
        /// <param name="holdAfterFailure">If <c>false</c> (the default), an exception from the call is passed on at once. If <c>true</c>, for a caller whose handling of a failure writes to the adapter database, the subject service, if it counted as paused, stays paused until maintenance ends before the exception is passed on, as thrown.</param>
        /// <returns>The call's result.</returns>
        Task<TResult> WaitForMyAdminCallAsync<TResult>(Func<Task<TResult>> call, CancellationToken cancellationToken, bool holdAfterFailure = false);

        /// <summary>
        /// Runs a call to the DIG API and returns its result. The DIG API helper retries a call that fails in most ways for as long as that goes on; the call writes nothing to the adapter database, and the write gate, <see cref="WriteDuringMyAdminCallAsync"/>, is not open to it.
        /// If the call lasts more than about 5 seconds, the subject service, <typeparamref name="T"/>, counts as paused for database maintenance (and <see cref="ServiceIsPausedForDatabaseMaintenance"/> is <c>true</c>) whenever maintenance is in progress while it goes on; if it did, and maintenance is still in progress when the call returns, this method returns only once maintenance ends. A call that ends sooner, as a healthy one does, is not held: the service pauses at its next maintenance wait instead.
        /// A service runs one such call at a time, and none while it runs a call to MyAdmin through <see cref="WaitForMyAdminCallAsync{TResult}(Func{Task{TResult}}, CancellationToken, bool)"/>: a second call started while one is running throws an <see cref="InvalidOperationException"/>.
        /// </summary>
        /// <typeparam name="TResult">The type of the call's result.</typeparam>
        /// <param name="call">Starts the call. The call should observe the <paramref name="cancellationToken"/>.</param>
        /// <param name="cancellationToken">The stop token. A stop ends any hold for maintenance after the call with an <see cref="OperationCanceledException"/>; the call itself is awaited, since the DIG API helper's calls take the stop token themselves.</param>
        /// <param name="holdAfterFailure">If <c>false</c> (the default), an exception from the call is passed on at once. If <c>true</c>, for a caller whose handling of a failure writes to the adapter database, the subject service, if it counted as paused, stays paused until maintenance ends before the exception is passed on, as thrown.</param>
        /// <returns>The call's result.</returns>
        Task<TResult> WaitForDIGCallAsync<TResult>(Func<Task<TResult>> call, CancellationToken cancellationToken, bool holdAfterFailure = false);

        /// <summary>
        /// Runs a write to the adapter database that a call to MyAdmin, running through <see cref="WaitForMyAdminCallAsync{TResult}(Func{Task{TResult}}, CancellationToken, bool)"/> for the subject service, <typeparamref name="T"/>, has to make: the write gate.
        /// While database maintenance is in progress, the gate waits, checking about once a second, until maintenance ends, and the service counts as paused meanwhile. The write then starts, and the service does not count as paused while it runs: no write starts while the service counts as paused, and the service does not start counting as paused during a write.
        /// The gate waits after anything the call does before the write, such as the MyAdmin API helper's wait for a rate-limit permit and its check of the session: after a long wait, the request that follows may carry a session that has expired meanwhile, which MyAdmin rejects before processing it, as it would without the gate.
        /// </summary>
        /// <param name="write">The write. It runs on the caller's flow, with whatever token the caller gives it.</param>
        /// <param name="cancellationToken">The stop token. A stop during the gate's wait throws an <see cref="OperationCanceledException"/>, and nothing is written, unless <paramref name="writeIfStopped"/> is <c>true</c>.</param>
        /// <param name="writeIfStopped">If <c>true</c>, a stop during the gate's wait ends the wait and starts the write, even during maintenance, for a write that must still be made at a stop: the service stops counting as paused first.</param>
        /// <exception cref="InvalidOperationException">No call to MyAdmin is running for the subject service through <see cref="WaitForMyAdminCallAsync{TResult}(Func{Task{TResult}}, CancellationToken, bool)"/>, so nothing would count it as paused. A call to the DIG API, or a wait for prerequisite services, does not open the gate.</exception>
        Task WriteDuringMyAdminCallAsync(Func<Task> write, CancellationToken cancellationToken, bool writeIfStopped = false);

        /// <summary>
        /// Checks whether any prerequisite services have been run and are currently running. If any of prerequisite services have not yet been run or are not currently running, details will be logged and the subject service, <typeparamref name="T"/>, will pause operation, repeating this check intermittently until all prerequisite services are running.
        /// If the wait lasts more than about a second, the subject service counts as paused for database maintenance whenever maintenance is in progress while it goes on; if it did, and maintenance is still in progress when the wait ends, this method returns only once maintenance ends.
        /// </summary>
        /// <param name="prerequisiteServices">A list of services upon which the dependent service depends.</param>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
        /// <returns></returns>
        Task WaitForPrerequisiteServicesIfNeededAsync(List<DIGAdapterService> prerequisiteServices, CancellationToken cancellationToken);

        /// <summary>
        /// Waits for the <paramref name="prerequisiteService"/> to log its next activity from the DateTime at which this method is called. Checks every minute until the service has logged its next activity.
        /// The subject service counts as paused for database maintenance during this wait, as in <see cref="WaitForPrerequisiteServicesIfNeededAsync"/>.
        /// </summary>
        /// <param name="prerequisiteService">The prerequisite service upon which to wait.</param>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
        /// <returns></returns>
        Task WaitForPrerequisiteServiceToProcessEntitiesAsync(DIGAdapterService prerequisiteService, CancellationToken cancellationToken);
    }
}
