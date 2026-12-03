using Microsoft.Extensions.Hosting;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace MyGeotabAPIAdapter
{
    /// <summary>
    /// Interface for a class that handles waiting for various reasons on behalf of a <see cref="BackgroundService"/>.
    /// </summary>
    /// <typeparam name="T">The <see cref="BackgroundService"/> represented by this <see cref="IBackgroundServiceAwaiter{T}"/> implementation.</typeparam>
    interface IBackgroundServiceAwaiter<T> where T : BackgroundService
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
        /// Adds a delay equivalent to the <paramref name="delayTimeSpan"/>. The delay will be interrupted if StateMachine State changes to <see cref="State.Waiting"/> for any reason, if cancellation is requested, or if the <paramref name="endEarlyCondition"/> (when supplied) is met once the <paramref name="minimumDelayBeforeEndingEarly"/> has elapsed.
        /// </summary>
        /// <param name="delayTimeSpan">The <see cref="TimeSpan"/> representing the delay interval.</param>
        /// <param name="intervalType">The <see cref="DelayIntervalType"/> for use in log messages.</param>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
        /// <param name="endEarlyCondition">An optional condition, checked about once a second during the delay, that ends the delay early when it returns <c>true</c>. An exception it throws ends the delay and is passed to the caller. If <c>null</c> (the default), the delay is interrupted only by a state change or cancellation.</param>
        /// <param name="minimumDelayBeforeEndingEarly">The minimum portion of the delay that must elapse before the <paramref name="endEarlyCondition"/> can end it. Defaults to <see cref="TimeSpan.Zero"/>, in which case the condition is checked from the start of the delay.</param>
        /// <returns></returns>
        Task WaitForConfiguredIntervalAsync(TimeSpan delayTimeSpan, DelayIntervalType intervalType, CancellationToken cancellationToken, Func<bool> endEarlyCondition = null, TimeSpan minimumDelayBeforeEndingEarly = default);

        /// <summary>
        /// Waits for the restoration of connectivity to the MyGeotab API or to the adapter database if connecticity to either is lost, effectively pausing the subject service, <see cref="T"/>.
        /// If the wait lasts more than about a second, the subject service counts as paused for database maintenance whenever maintenance is in progress while it goes on; if it did, and maintenance is still in progress when connectivity is restored, this method returns only once maintenance ends.
        /// </summary>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
        /// <returns><c>true</c> if wait was needed; otherwise, <c>false</c></returns>
        Task<bool> WaitForConnectivityRestorationIfNeededAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Waits for the <paramref name="delay"/>, effectively pausing the subject service, <see cref="T"/>, which must write nothing to the adapter database while it waits. Unlike <see cref="WaitForConfiguredIntervalAsync"/>, the wait is not ended by a state change.
        /// If the wait lasts more than about a second, the subject service counts as paused for database maintenance whenever maintenance is in progress while it goes on; if it did, and maintenance is still in progress when the delay ends, this method returns only once maintenance ends.
        /// </summary>
        /// <param name="delay">The <see cref="TimeSpan"/> to wait for.</param>
        /// <param name="waitDescription">What the service is waiting for, as the log lines describe the wait if the service counts as paused for database maintenance during it: "until its next scheduled start", for example.</param>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>. A stop ends the wait, and any hold for maintenance after it, with an <see cref="OperationCanceledException"/>.</param>
        /// <returns></returns>
        Task WaitForDelayAsync(TimeSpan delay, string waitDescription, CancellationToken cancellationToken);

        /// <summary>
        /// Runs a wait that the caller supplies, during which the subject service, <see cref="T"/>, writes nothing to the adapter database: a wait for something that another service, which may itself be paused for database maintenance, has to do first, for example.
        /// If the wait lasts more than about a second, the subject service counts as paused for database maintenance (and <see cref="ServiceIsPausedForDatabaseMaintenance"/> is <c>true</c>) whenever maintenance is in progress while it goes on; if it did, and maintenance is still in progress when the wait ends, this method returns only once maintenance ends.
        /// </summary>
        /// <param name="startWait">Starts the wait. The wait should observe the <paramref name="cancellationToken"/>.</param>
        /// <param name="waitDescription">What the service is waiting for, as the log lines describe the wait if the service counts as paused for database maintenance during it: "for prerequisite services", for example.</param>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>. A stop ends any hold for maintenance after the wait with an <see cref="OperationCanceledException"/>.</param>
        /// <returns></returns>
        Task WaitAsPausedDuringDatabaseMaintenanceAsync(Func<Task> startWait, string waitDescription, CancellationToken cancellationToken);

        /// <summary>
        /// Runs a call to MyGeotab, during which the subject service, <see cref="T"/>, must write nothing to the adapter database and start no read from it. The MyGeotab API helper retries a call that times out, or that MyGeotab answers with "service temporarily unavailable", for as long as that goes on.
        /// If the call lasts more than about a second, the subject service counts as paused for database maintenance whenever maintenance is in progress while it goes on; if it did, and maintenance is still in progress when the call returns, this method returns only once maintenance ends.
        /// </summary>
        /// <param name="call">Starts the call.</param>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>. A stop ends any hold for maintenance after the call with an <see cref="OperationCanceledException"/>; the call itself is awaited, since the MyGeotab API helper's calls take no token.</param>
        /// <param name="holdAfterFailure">If <c>false</c> (the default), an exception from the call is passed on at once. If <c>true</c>, for a caller whose handling of a failure writes to the adapter database, the subject service, if it counted as paused, stays paused until maintenance ends before the exception is passed on, as thrown.</param>
        /// <returns><c>true</c> if the subject service counted as paused for database maintenance when the call returned, and so was held until maintenance ended; otherwise, <c>false</c>.</returns>
        Task<bool> WaitForMyGeotabCallAsync(Func<Task> call, CancellationToken cancellationToken, bool holdAfterFailure = false);

        /// <summary>
        /// Runs a call to MyGeotab and returns its result, as <see cref="WaitForMyGeotabCallAsync(Func{Task}, CancellationToken, bool)"/> does, during which the subject service, <see cref="T"/>, must write nothing to the adapter database and start no read from it.
        /// </summary>
        /// <typeparam name="TResult">The type of the call's result.</typeparam>
        /// <param name="call">Starts the call.</param>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>, as for <see cref="WaitForMyGeotabCallAsync(Func{Task}, CancellationToken, bool)"/>.</param>
        /// <param name="holdAfterFailure">As for <see cref="WaitForMyGeotabCallAsync(Func{Task}, CancellationToken, bool)"/>.</param>
        /// <returns>The call's result.</returns>
        Task<TResult> WaitForMyGeotabCallAsync<TResult>(Func<Task<TResult>> call, CancellationToken cancellationToken, bool holdAfterFailure = false);

        /// <summary>
        /// Waits for the completion of database maintenance (if underway), effectively pausing the subject service, <see cref="T"/>.
        /// </summary>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
        Task WaitForDatabaseMaintenanceCompletionIfNeededAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Checks whether any prerequisite services have been run and are currently running. If any of prerequisite services have not yet been run or are not currently running, details will be logged and the subject service, <see cref="T"/>, will pause operation, repeating this check intermittently until all prerequisite services are running.
        /// If the wait lasts more than about a second, the subject service counts as paused for database maintenance whenever maintenance is in progress while it goes on; if it did, and maintenance is still in progress when the prerequisite services are running, this method returns only once maintenance ends.
        /// </summary>
        /// <param name="prerequisiteServices">A list of services upon which the dependent service depends.</param>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
        /// <returns></returns>
        Task WaitForPrerequisiteServicesIfNeededAsync(List<AdapterService> prerequisiteServices, CancellationToken cancellationToken);

        /// <summary>
        /// Waits for the <paramref name="prerequisiteService"/> to log its next activity from the DateTime at which this method is called. Checks every 10 seconds until the service has logged its next activity.
        /// If the wait lasts more than about a second, the subject service counts as paused for database maintenance whenever maintenance is in progress while it goes on; if it did, and maintenance is still in progress when the prerequisite service logs its activity, this method returns only once maintenance ends.
        /// </summary>
        /// <param name="prerequisiteService">The prerequisite service upon which to wait.</param>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
        /// <returns></returns>
        Task WaitForPrerequisiteServiceToProcessEntitiesAsync(AdapterService prerequisiteService, CancellationToken cancellationToken);
    }
}
