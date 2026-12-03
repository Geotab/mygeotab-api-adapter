using Geotab.Checkmate.ObjectModel.Fuel;
using Moq;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.EntityPersisters;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.GeotabObjectMappers;
using MyGeotabAPIAdapter.Helpers;
using MyGeotabAPIAdapter.Logging;
using MyGeotabAPIAdapter.MyGeotabAPI;
using MyGeotabAPIAdapter.Services;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// A service waiting for connectivity restoration, in <see cref="BackgroundServiceAwaiter{T}.WaitForConnectivityRestorationIfNeededAsync"/>,
    /// writes nothing to the adapter database, so it counts as paused while database maintenance is in progress. A MyGeotab
    /// outage leaves the adapter database up, so maintenance can start while services sit in this wait; without the mark,
    /// the maintenance service waits for them until its time limit, then skips Level 2 or fails the periodic partition run.
    /// Most callers go straight into an iteration that writes to the adapter database once the wait returns, so a service
    /// counted as paused there must stay in the wait until maintenance ends, even if connectivity comes back first. The tests
    /// use the real <see cref="StateMachine2{T}"/>, which the maintenance service asks which services it is still waiting
    /// for. <see cref="ZoneTypeProcessor2"/> stands for any service on the state machine's list; it is one that no other test
    /// class runs a real awaiter for, because what the awaiter logs is captured across test classes running at the same time,
    /// and other classes' log tests count the lines of the services they use.
    /// </summary>
    public class BackgroundServiceAwaiterConnectivityWaitPauseTests
    {
        const string ServiceName = nameof(ZoneTypeProcessor2);
        static readonly TimeSpan MarkTimeout = TimeSpan.FromSeconds(10);
        // A stop ends the wait at once.
        static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(2);
        // The wait checks for restoration every second; the rest is a margin for a busy machine.
        static readonly TimeSpan RestorationLimit = TimeSpan.FromSeconds(2.5);
        static readonly List<AdapterService> Prerequisites = new() { AdapterService.DatabaseMaintenanceService2 };

        /// <summary>
        /// A state machine past initialisation with the service on its list and registered as taking part in maintenance
        /// pauses, as a listed service's StartAsync registers it when enabled.
        /// </summary>
        static StateMachine2<DbMyGeotabVersionInfo2> CreateStateMachine()
        {
            var options = new List<ServiceOptions> { new() { ServiceName = ServiceName, PauseForDatabaseMaintenance = true } };
            var stateMachine = new StateMachine2<DbMyGeotabVersionInfo2>(Mock.Of<IAdapterConfiguration>(), Mock.Of<IMyGeotabAPIHelper>(), options);
            stateMachine.SetStateReason(StateReason.ApplicationNotInitialized, false);
            stateMachine.RegisterService(ServiceName, true);
            return stateMachine;
        }

        /// <summary>
        /// The real awaiter over a prerequisite checker whose waits end at once.
        /// </summary>
        static BackgroundServiceAwaiter<ZoneTypeProcessor2> CreateAwaiter(IStateMachine2<DbMyGeotabVersionInfo2> stateMachine) =>
            new(Mock.Of<IPrerequisiteServiceChecker<DbOServiceTracking2>>(), stateMachine);

        static bool IsMarkedPaused(IStateMachine2<DbMyGeotabVersionInfo2> stateMachine) =>
            stateMachine.GetServicePauseStatuses().TryGetValue(ServiceName, out var paused) && paused;

        static bool IsWaitedFor(IStateMachine2<DbMyGeotabVersionInfo2> stateMachine) =>
            stateMachine.GetServicesNotYetPausedForDbMaintenance().Split(", ", StringSplitOptions.RemoveEmptyEntries).Contains(ServiceName);

        static async Task<bool> BecomesTrueWithinAsync(Func<bool> condition, TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                if (condition())
                {
                    return true;
                }
                await Task.Delay(50, TestContext.Current.CancellationToken);
            }
            return condition();
        }

        /// <summary>
        /// A token source for a wait, linked to the test's own token so that a timed-out test ends its wait too.
        /// </summary>
        static CancellationTokenSource CreateWaitTokenSource() =>
            CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

#pragma warning disable VSTHRD003 // Avoid awaiting foreign Tasks: each wait is the test's own, started by it.
        /// <summary>
        /// Stops the wait, or the loop, and observes its end: the connectivity wait swallows the cancellation; a loop's own
        /// delay throws it.
        /// </summary>
        static async Task StopAsync(CancellationTokenSource waitTokenSource, Task wait)
        {
            await waitTokenSource.CancelAsync();
            try
            {
                await wait.WaitAsync(MarkTimeout, TestContext.Current.CancellationToken);
            }
            catch (OperationCanceledException)
            {
            }
        }

        /// <summary>
        /// Asserts that the wait ends, without an exception, within <paramref name="timeout"/>, and returns its result.
        /// </summary>
        static async Task<bool> AssertEndsAsync(Task<bool> wait, TimeSpan timeout, string description)
        {
            await AsyncAssert.CompletesWithinAsync(() => wait, timeout, description, TestContext.Current.CancellationToken);
            return await wait;
        }
#pragma warning restore VSTHRD003

        /// <summary>
        /// Repro: a service waiting for MyGeotab to come back when maintenance starts must count as paused, so that the
        /// maintenance service no longer waits for it.
        /// </summary>
        [Fact(Timeout = 60000)]
        public async Task WhileWaitingForConnectivity_MaintenanceStarts_TheServiceCountsAsPaused()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);
            stateMachine.SetStateReason(StateReason.MyGeotabNotAvailable, true);
            using var waitTokenSource = CreateWaitTokenSource();
            var wait = awaiter.WaitForConnectivityRestorationIfNeededAsync(waitTokenSource.Token);
            try
            {
                await Task.Delay(200, TestContext.Current.CancellationToken);
                Assert.False(IsMarkedPaused(stateMachine), "The service was marked paused before maintenance started.");

                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
                var paused = await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine) && !IsWaitedFor(stateMachine), MarkTimeout);

                Assert.False(wait.IsCompleted, "The connectivity wait ended although MyGeotab was still unavailable.");
                Assert.True(paused, $"Maintenance was still waiting for {ServiceName} after {MarkTimeout.TotalSeconds} seconds in its connectivity wait.");
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                await StopAsync(waitTokenSource, wait);
            }
        }

        /// <summary>
        /// Repro, end to end: the real <see cref="DatabaseMaintenanceService2.PauseOtherServicesForDatabaseMaintenanceAsync"/>
        /// must see every service paused, rather than time out, while a listed service's loop sits in its connectivity wait
        /// during a MyGeotab outage.
        /// </summary>
        [Fact(Timeout = 60000)]
        public async Task MaintenancePause_WithAServiceInItsConnectivityWait_Completes()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);
            stateMachine.SetStateReason(StateReason.MyGeotabNotAvailable, true);
            using var loopTokenSource = CreateWaitTokenSource();
            // The top of a service's loop, as the processors' loops run it.
            var loop = Task.Run(async () =>
            {
                while (!loopTokenSource.Token.IsCancellationRequested)
                {
                    await awaiter.WaitForPrerequisiteServicesIfNeededAsync(Prerequisites, loopTokenSource.Token);
                    await awaiter.WaitForDatabaseMaintenanceCompletionIfNeededAsync(loopTokenSource.Token);
                    await awaiter.WaitForConnectivityRestorationIfNeededAsync(loopTokenSource.Token);
                    await Task.Delay(50, loopTokenSource.Token);
                }
            }, TestContext.Current.CancellationToken);
            try
            {
                await Task.Delay(200, TestContext.Current.CancellationToken);

                var maintenance = CreateMaintenanceService(stateMachine, TimeSpan.FromSeconds(8));
                using var methodTokenSource = new CancellationTokenSource();
                var allPaused = await maintenance.PauseOtherServicesForDatabaseMaintenanceAsync(methodTokenSource, TestContext.Current.CancellationToken, false, null);
                var notYetPaused = stateMachine.GetServicesNotYetPausedForDbMaintenance();

                Assert.True(allPaused, $"The maintenance pause timed out waiting for: {notYetPaused}, in its connectivity wait.");
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                await StopAsync(loopTokenSource, loop);
            }
        }

        /// <summary>
        /// Repro, the hold: once maintenance has counted the service as paused in its connectivity wait, the wait must not
        /// return when connectivity comes back while maintenance still runs, since the caller would go straight to its writes.
        /// It returns, true, once maintenance ends.
        /// </summary>
        [Fact(Timeout = 60000)]
        public async Task ConnectivityRestoredDuringMaintenance_TheWaitHoldsTheServiceUntilMaintenanceEnds()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);
            stateMachine.SetStateReason(StateReason.MyGeotabNotAvailable, true);
            using var waitTokenSource = CreateWaitTokenSource();
            var wait = awaiter.WaitForConnectivityRestorationIfNeededAsync(waitTokenSource.Token);
            try
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout),
                    $"Precondition: the service was not marked paused within {MarkTimeout.TotalSeconds} seconds of maintenance starting while it waited for connectivity.");

                stateMachine.SetStateReason(StateReason.MyGeotabNotAvailable, false);
                await Task.Delay(TimeSpan.FromSeconds(2.5), TestContext.Current.CancellationToken);
                Assert.False(wait.IsCompleted, "The connectivity wait let the service go back to work during maintenance.");
                Assert.True(IsMarkedPaused(stateMachine), "The service stopped counting as paused during maintenance.");

                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                var restored = await AssertEndsAsync(wait, MarkTimeout, "The connectivity wait after maintenance");
                Assert.True(restored, "The connectivity wait returned false after connectivity was restored.");
                Assert.False(IsMarkedPaused(stateMachine), "The mark stayed after the wait ended.");
                Assert.False(awaiter.ServiceIsPausedForDatabaseMaintenance);
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                await StopAsync(waitTokenSource, wait);
            }
        }

        /// <summary>
        /// Repro, the hold, at a processor: <see cref="FuelAndEnergyUsedProcessor2"/>, like most processors, starts its
        /// iteration (a read of its tracking row, then the batch's writes and a write of that row) as soon as its connectivity
        /// wait returns, with no maintenance wait in between. With connectivity restored while maintenance still runs, it must
        /// touch the adapter database only once maintenance has ended. It has the real awaiter and the real state machine,
        /// behind a wrapper that records the exceptions handed to it instead of ending the process at a fatal one; its first
        /// tracking write stops it.
        /// </summary>
        [Fact(Timeout = 60000)]
        public async Task Processor_ConnectivityRestoredDuringMaintenance_TouchesTheAdapterDatabaseOnlyAfterMaintenanceEnds()
        {
            const string ProcessorName = nameof(FuelAndEnergyUsedProcessor2);
            var options = new List<ServiceOptions> { new() { ServiceName = ProcessorName, PauseForDatabaseMaintenance = true } };
            var realStateMachine = new StateMachine2<DbMyGeotabVersionInfo2>(Mock.Of<IAdapterConfiguration>(), Mock.Of<IMyGeotabAPIHelper>(), options);
            realStateMachine.SetStateReason(StateReason.ApplicationNotInitialized, false);
            realStateMachine.RegisterService(ProcessorName, true);
            var stateMachine = new ExceptionRecordingStateMachine(realStateMachine);
            using var stoppingTokenSource = CreateWaitTokenSource();
            // Each adapter database call, and whether maintenance was in progress when it came.
            var databaseCalls = new ConcurrentQueue<(string Call, bool DuringMaintenance)>();
            bool IsMaintenanceInProgress() => stateMachine.IsStateReasonActive(StateReason.AdapterDatabaseMaintenance);
            var tracker = new Mock<IServiceTracker<DbOServiceTracking2>>();
            tracker.Setup(serviceTracker => serviceTracker.GetFuelAndEnergyUsedService2InfoAsync())
                .Callback(() => databaseCalls.Enqueue(("tracking read", IsMaintenanceInProgress())))
                .ReturnsAsync(new DbOServiceTracking2());
            tracker.Setup(serviceTracker => serviceTracker.UpdateDbOServiceTrackingRecordAsync(It.IsAny<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>(),
                    AdapterService.FuelAndEnergyUsedProcessor2, It.IsAny<DateTime?>(), It.IsAny<long?>()))
                .Returns(() =>
                {
                    databaseCalls.Enqueue(("tracking write", IsMaintenanceInProgress()));
                    return stoppingTokenSource.CancelAsync();
                });
            var processor = new FuelAndEnergyUsedProcessor2(Mock.Of<IAdapterConfiguration>(), Mock.Of<IAdapterEnvironment<DbOServiceTracking2>>(),
                new BackgroundServiceAwaiter<FuelAndEnergyUsedProcessor2>(Mock.Of<IPrerequisiteServiceChecker<DbOServiceTracking2>>(), stateMachine), new ExceptionHelper(),
                Mock.Of<IGenericEntityPersister<DbStgFuelAndEnergyUsed2>>(), new FixedBatchFeeder<FuelAndEnergyUsed>(), new FixedDeviceFilterer(true), Mock.Of<IGeotabIdConverter>(),
                Mock.Of<IGeotabFuelAndEnergyUsedDbStgFuelAndEnergyUsed2ObjectMapper>(), Mock.Of<IMyGeotabAPIHelper>(), tracker.Object, stateMachine,
                ApiServiceStopTests.CreateAdapterContext(DataAccessProviderType.PostgreSQL).Object, new Mock<IGcapBatchManifestRecorder>(MockBehavior.Strict).Object,
                Mock.Of<IGcapWriterStatusReporter>(), Mock.Of<IAdapterStopTokens>());
            stateMachine.SetStateReason(StateReason.MyGeotabNotAvailable, true);

            var run = ApiServiceStopTests.StartExecuteAsync(processor, stoppingTokenSource.Token);
            try
            {
                await Task.Delay(200, TestContext.Current.CancellationToken);
                Assert.True(databaseCalls.IsEmpty, "Precondition: the processor's iteration ran while MyGeotab was unavailable.");

                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
                var marked = await BecomesTrueWithinAsync(() => stateMachine.GetServicePauseStatuses().TryGetValue(ProcessorName, out var paused) && paused, MarkTimeout);
                stateMachine.SetStateReason(StateReason.MyGeotabNotAvailable, false);
                // The wait checks for restoration every second.
                await Task.Delay(TimeSpan.FromSeconds(2.5), TestContext.Current.CancellationToken);
                var callsDuringMaintenance = databaseCalls.Count;

                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                var wrote = await BecomesTrueWithinAsync(() => databaseCalls.Any(databaseCall => databaseCall.Call == "tracking write"), MarkTimeout);

                Assert.True(callsDuringMaintenance == 0, $"The processor went back to the adapter database during maintenance: {string.Join(", ", databaseCalls)}.");
                Assert.True(marked, $"Precondition: the processor was not marked paused within {MarkTimeout.TotalSeconds} seconds of maintenance starting while it waited for connectivity.");
                Assert.True(wrote, "The processor's iteration did not run once maintenance ended.");
                Assert.DoesNotContain(databaseCalls, databaseCall => databaseCall.DuringMaintenance);
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                stateMachine.SetStateReason(StateReason.MyGeotabNotAvailable, false);
                await stoppingTokenSource.CancelAsync();
                await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            }

            Assert.DoesNotContain(stateMachine.HandledExceptions, handled => handled.LogLevel == NLogLogLevelName.Fatal);
        }

        /// <summary>
        /// Guard: with no maintenance, the connectivity wait never marks the service, and returns true soon after
        /// connectivity comes back.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task WithoutMaintenance_TheWaitReturnsTrueOnRestorationAndNeverMarksTheService()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);
            stateMachine.SetStateReason(StateReason.MyGeotabNotAvailable, true);
            using var waitTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var wait = awaiter.WaitForConnectivityRestorationIfNeededAsync(waitTokenSource.Token);
            try
            {
                var markedWhileWaiting = await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine) || awaiter.ServiceIsPausedForDatabaseMaintenance, TimeSpan.FromSeconds(2.5));
                Assert.False(wait.IsCompleted, "The connectivity wait ended although MyGeotab was still unavailable.");

                var stopwatch = System.Diagnostics.Stopwatch.StartNew();
                stateMachine.SetStateReason(StateReason.MyGeotabNotAvailable, false);
                var restored = await AssertEndsAsync(wait, MarkTimeout, "The connectivity wait");
                stopwatch.Stop();

                Assert.True(restored, "The connectivity wait returned false after connectivity was restored.");
                Assert.False(markedWhileWaiting, "The service was marked paused with no maintenance in progress.");
                Assert.False(IsMarkedPaused(stateMachine));
                Assert.True(stopwatch.Elapsed < RestorationLimit, $"The wait returned {stopwatch.Elapsed.TotalMilliseconds:0} ms after connectivity was restored.");
            }
            finally
            {
                await StopAsync(waitTokenSource, wait);
            }
        }

        /// <summary>
        /// Guard: a stop ends the connectivity wait at once and it returns false, without an exception, as before; the service
        /// is left unmarked. With maintenance in progress too, the stop comes after the wait's first check interval.
        /// </summary>
        [Theory(Timeout = 30000)]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AStop_EndsTheWaitWithFalseAndLeavesTheServiceUnmarked(bool duringMaintenance)
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);
            stateMachine.SetStateReason(StateReason.MyGeotabNotAvailable, true);
            using var waitTokenSource = CreateWaitTokenSource();
            var wait = awaiter.WaitForConnectivityRestorationIfNeededAsync(waitTokenSource.Token);
            try
            {
                if (duringMaintenance)
                {
                    stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
                }
                await Task.Delay(TimeSpan.FromSeconds(1.5), TestContext.Current.CancellationToken);
                Assert.False(wait.IsCompleted, "The connectivity wait ended although MyGeotab was still unavailable.");

                await waitTokenSource.CancelAsync();
                var restored = await AssertEndsAsync(wait, StopTimeout, "The connectivity wait after a stop");

                Assert.False(restored, "The connectivity wait returned true at a stop.");
                Assert.False(IsMarkedPaused(stateMachine), "The mark stayed after the wait was stopped.");
                Assert.False(awaiter.ServiceIsPausedForDatabaseMaintenance);
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                await StopAsync(waitTokenSource, wait);
            }
        }

        /// <summary>
        /// Maintenance ends while connectivity is still lost: the mark is cleared, and the wait goes on until connectivity is
        /// restored, then returns true.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task MaintenanceEndsWhileWaiting_TheMarkIsClearedAndTheWaitGoesOn()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);
            stateMachine.SetStateReason(StateReason.MyGeotabNotAvailable, true);
            using var waitTokenSource = CreateWaitTokenSource();
            var wait = awaiter.WaitForConnectivityRestorationIfNeededAsync(waitTokenSource.Token);
            try
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine) && awaiter.ServiceIsPausedForDatabaseMaintenance, MarkTimeout), "The service was not marked paused.");

                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                Assert.True(await BecomesTrueWithinAsync(() => !IsMarkedPaused(stateMachine) && !awaiter.ServiceIsPausedForDatabaseMaintenance, MarkTimeout), "The mark stayed after maintenance ended.");
                await Task.Delay(TimeSpan.FromSeconds(1.5), TestContext.Current.CancellationToken);
                Assert.False(wait.IsCompleted, "The connectivity wait ended when maintenance ended, before connectivity was restored.");

                stateMachine.SetStateReason(StateReason.MyGeotabNotAvailable, false);
                var restored = await AssertEndsAsync(wait, MarkTimeout, "The connectivity wait");
                Assert.True(restored, "The connectivity wait returned false after connectivity was restored.");
                Assert.False(IsMarkedPaused(stateMachine));
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                await StopAsync(waitTokenSource, wait);
            }
        }

        /// <summary>
        /// A new maintenance request resets every service's mark (StateMachine2.SetStateReason). A service still waiting for
        /// connectivity must count as paused again, rather than hold the new run.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task AMarkResetWhileWaiting_IsRestored()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);
            stateMachine.SetStateReason(StateReason.MyGeotabNotAvailable, true);
            using var waitTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var wait = awaiter.WaitForConnectivityRestorationIfNeededAsync(waitTokenSource.Token);
            try
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");

                // As SetStateReason does for every service when a new maintenance run asks the services to pause.
                stateMachine.UpdateServicePauseStatus(ServiceName, false);
                var restored = await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout);

                Assert.True(restored, "The service's mark was not restored after a reset.");
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                await StopAsync(waitTokenSource, wait);
            }
        }

        /// <summary>
        /// A new maintenance request while the service is held after connectivity came back (back-to-back runs) resets its
        /// mark; the service, still held, must count as paused again.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task AMarkResetWhileHeld_IsRestored()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);
            stateMachine.SetStateReason(StateReason.MyGeotabNotAvailable, true);
            using var waitTokenSource = CreateWaitTokenSource();
            var wait = awaiter.WaitForConnectivityRestorationIfNeededAsync(waitTokenSource.Token);
            try
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");
                stateMachine.SetStateReason(StateReason.MyGeotabNotAvailable, false);
                await Task.Delay(TimeSpan.FromSeconds(1.5), TestContext.Current.CancellationToken);
                Assert.False(wait.IsCompleted, "The connectivity wait let the service go back to work during maintenance.");

                // As SetStateReason does for every service when a new maintenance run asks the services to pause.
                stateMachine.UpdateServicePauseStatus(ServiceName, false);
                var restored = await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout);

                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                Assert.True(await AssertEndsAsync(wait, MarkTimeout, "The connectivity wait after maintenance"), "The connectivity wait returned false after connectivity was restored.");
                Assert.True(restored, "The service's mark was not restored after a reset while it was held.");
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                await StopAsync(waitTokenSource, wait);
            }
        }

        /// <summary>
        /// A stop while the service is held after connectivity came back mid-maintenance ends the wait at once; it returns
        /// false, without an exception, as at any stop, and the mark is cleared.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task AStopWhileHeld_EndsTheWaitWithFalseAndClearsTheMark()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);
            stateMachine.SetStateReason(StateReason.MyGeotabNotAvailable, true);
            using var waitTokenSource = CreateWaitTokenSource();
            var wait = awaiter.WaitForConnectivityRestorationIfNeededAsync(waitTokenSource.Token);
            try
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");
                stateMachine.SetStateReason(StateReason.MyGeotabNotAvailable, false);
                await Task.Delay(TimeSpan.FromSeconds(1.5), TestContext.Current.CancellationToken);
                Assert.False(wait.IsCompleted, "The connectivity wait let the service go back to work during maintenance.");

                await waitTokenSource.CancelAsync();
                var restored = await AssertEndsAsync(wait, StopTimeout, "The connectivity wait after a stop");

                Assert.False(restored, "The connectivity wait returned true at a stop.");
                Assert.False(IsMarkedPaused(stateMachine), "The mark stayed after the wait was stopped.");
                Assert.False(awaiter.ServiceIsPausedForDatabaseMaintenance);
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                await StopAsync(waitTokenSource, wait);
            }
        }

        /// <summary>
        /// With connectivity not lost, the method returns false at once, as before, even during maintenance, and doesn't mark
        /// the service: it then pauses at its loop's maintenance wait.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ConnectivityNotLost_ReturnsFalseAtOnceAndDoesNotMarkTheService()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);
            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
            try
            {
                var wait = awaiter.WaitForConnectivityRestorationIfNeededAsync(TestContext.Current.CancellationToken);

                Assert.True(wait.IsCompleted, "The connectivity wait did not return at once with connectivity not lost.");
                Assert.False(await wait, "The connectivity wait returned true with connectivity not lost.");
                Assert.False(IsMarkedPaused(stateMachine));
                Assert.False(awaiter.ServiceIsPausedForDatabaseMaintenance);
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
            }
        }

        // The log tests use a service of their own: what the awaiter logs is captured across test classes running at the same
        // time, by service name, and this class's other tests log for ZoneTypeProcessor2.
        const string LogServiceName = nameof(UserProcessor2);

        static BackgroundServiceAwaiter<UserProcessor2> CreateLogAwaiter(out StateMachine2<DbMyGeotabVersionInfo2> stateMachine)
        {
            var options = new List<ServiceOptions> { new() { ServiceName = LogServiceName, PauseForDatabaseMaintenance = true } };
            stateMachine = new StateMachine2<DbMyGeotabVersionInfo2>(Mock.Of<IAdapterConfiguration>(), Mock.Of<IMyGeotabAPIHelper>(), options);
            stateMachine.SetStateReason(StateReason.ApplicationNotInitialized, false);
            stateMachine.RegisterService(LogServiceName, true);
            return new(Mock.Of<IPrerequisiteServiceChecker<DbOServiceTracking2>>(), stateMachine);
        }

        static bool IsLogServiceMarkedPaused(IStateMachine2<DbMyGeotabVersionInfo2> stateMachine) =>
            stateMachine.GetServicePauseStatuses().TryGetValue(LogServiceName, out var paused) && paused;

        static LogLineCapture CaptureAwaiterLog() => new(typeof(BackgroundServiceAwaiter<>));

        static List<string> LogServiceLines(LogLineCapture capture) =>
            capture.Lines.Where(line => line.Contains(" " + LogServiceName + " ", StringComparison.Ordinal)).ToList();

        const string ConnectivityPausingLine = "INFO|******** PAUSING SERVICE: " + LogServiceName + " while waiting for connectivity restoration.";
        const string ConnectivityResumingLine = "INFO|******** RESUMING SERVICE: " + LogServiceName + " after connectivity restoration.";
        const string ConnectivityCancellationLine = "WARN|******** CANCELLATION REQUESTED while " + LogServiceName + " is waiting for connectivity restoration.";
        const string MaintenancePausingLine = "INFO|******** PAUSING SERVICE: " + LogServiceName + " for database maintenance while it waits for connectivity restoration.";
        const string MaintenanceStillWaitingLine = "INFO|******** RESUMING SERVICE: " + LogServiceName + " after database maintenance. It is still waiting for connectivity restoration.";
        const string MaintenanceResumingLine = "INFO|******** RESUMING SERVICE: " + LogServiceName + " after database maintenance.";
        const string MaintenanceCancellationLine = "WARN|******** CANCELLATION REQUESTED while " + LogServiceName + " is paused for database maintenance after or during its wait for connectivity restoration.";

        /// <summary>
        /// Maintenance starts and ends during the wait, then connectivity is restored: the connectivity lines as before, with
        /// one line for the maintenance pause and one saying the service resumed but still waits, in that order.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task Log_MaintenanceStartsAndEndsWhileWaiting_ThePausingAndStillWaitingLinesBetweenTheConnectivityLines()
        {
            using var capture = CaptureAwaiterLog();
            var awaiter = CreateLogAwaiter(out var stateMachine);
            stateMachine.SetStateReason(StateReason.MyGeotabNotAvailable, true);
            var wait = awaiter.WaitForConnectivityRestorationIfNeededAsync(TestContext.Current.CancellationToken);

            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
            Assert.True(await BecomesTrueWithinAsync(() => IsLogServiceMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");
            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
            Assert.True(await BecomesTrueWithinAsync(() => !IsLogServiceMarkedPaused(stateMachine), MarkTimeout), "The mark stayed after maintenance ended.");
            stateMachine.SetStateReason(StateReason.MyGeotabNotAvailable, false);
            Assert.True(await AssertEndsAsync(wait, MarkTimeout, "The connectivity wait"));

            Assert.Equal(new[] { ConnectivityPausingLine, MaintenancePausingLine, MaintenanceStillWaitingLine, ConnectivityResumingLine }, LogServiceLines(capture));
        }

        /// <summary>
        /// Connectivity is restored during maintenance and the service is held until maintenance ends: the maintenance
        /// PAUSING and RESUMING lines between the connectivity lines.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task Log_HeldUntilMaintenanceEnds_ThePausingAndResumingLinesBetweenTheConnectivityLines()
        {
            using var capture = CaptureAwaiterLog();
            var awaiter = CreateLogAwaiter(out var stateMachine);
            stateMachine.SetStateReason(StateReason.MyGeotabNotAvailable, true);
            var wait = awaiter.WaitForConnectivityRestorationIfNeededAsync(TestContext.Current.CancellationToken);
            try
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
                Assert.True(await BecomesTrueWithinAsync(() => IsLogServiceMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");
                stateMachine.SetStateReason(StateReason.MyGeotabNotAvailable, false);
                await Task.Delay(TimeSpan.FromSeconds(1.5), TestContext.Current.CancellationToken);
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                Assert.True(await AssertEndsAsync(wait, MarkTimeout, "The connectivity wait after maintenance"));

                Assert.Equal(new[] { ConnectivityPausingLine, MaintenancePausingLine, MaintenanceResumingLine, ConnectivityResumingLine }, LogServiceLines(capture));
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
            }
        }

        /// <summary>
        /// A stop while the service is held: both cancellation warnings, and no maintenance RESUMING line, since maintenance is
        /// still running; the connectivity wait's own RESUMING line comes last, as at any stop.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task Log_AStopWhileHeld_LogsBothCancellationWarnings()
        {
            using var capture = CaptureAwaiterLog();
            var awaiter = CreateLogAwaiter(out var stateMachine);
            stateMachine.SetStateReason(StateReason.MyGeotabNotAvailable, true);
            using var waitTokenSource = CreateWaitTokenSource();
            var wait = awaiter.WaitForConnectivityRestorationIfNeededAsync(waitTokenSource.Token);
            try
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
                Assert.True(await BecomesTrueWithinAsync(() => IsLogServiceMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");
                stateMachine.SetStateReason(StateReason.MyGeotabNotAvailable, false);
                await Task.Delay(TimeSpan.FromSeconds(1.5), TestContext.Current.CancellationToken);
                await waitTokenSource.CancelAsync();
                Assert.False(await AssertEndsAsync(wait, StopTimeout, "The connectivity wait after a stop"));

                Assert.Equal(new[] { ConnectivityPausingLine, MaintenancePausingLine, MaintenanceCancellationLine, ConnectivityCancellationLine, ConnectivityResumingLine }, LogServiceLines(capture));
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                await StopAsync(waitTokenSource, wait);
            }
        }

        /// <summary>
        /// A connectivity wait with no maintenance logs only the connectivity lines, as before.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task Log_WithoutMaintenance_OnlyTheConnectivityLines()
        {
            using var capture = CaptureAwaiterLog();
            var awaiter = CreateLogAwaiter(out var stateMachine);
            stateMachine.SetStateReason(StateReason.MyGeotabNotAvailable, true);
            var wait = awaiter.WaitForConnectivityRestorationIfNeededAsync(TestContext.Current.CancellationToken);

            await Task.Delay(TimeSpan.FromSeconds(2.5), TestContext.Current.CancellationToken);
            stateMachine.SetStateReason(StateReason.MyGeotabNotAvailable, false);
            Assert.True(await AssertEndsAsync(wait, MarkTimeout, "The connectivity wait"));

            Assert.Equal(new[] { ConnectivityPausingLine, ConnectivityResumingLine }, LogServiceLines(capture));
        }

        static DatabaseMaintenanceService2 CreateMaintenanceService(IStateMachine2<DbMyGeotabVersionInfo2> stateMachine, TimeSpan pauseTimeout)
        {
            var environment = new Mock<IAdapterEnvironment<DbOServiceTracking2>>();
            environment.Setup(adapterEnvironment => adapterEnvironment.AdapterMachineName).Returns("TEST-HOST");
            var context = new Mock<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>();
            context.Setup(unitOfWorkContext => unitOfWorkContext.ProviderType).Returns(DataAccessProviderType.NullValue);
            context.Setup(unitOfWorkContext => unitOfWorkContext.CreateUnitOfWork(It.IsAny<Databases>())).Returns(() => new UnitOfWork(new FakeDbConnection("adapter", []), 30));
            return new DatabaseMaintenanceService2(Mock.Of<IAdapterConfiguration>(), environment.Object, Mock.Of<IAdapterDatabaseObjectNames>(),
                new NoWaitAwaiter<DatabaseMaintenanceService2>(), Mock.Of<IDateTimeHelper>(), Mock.Of<IExceptionHelper>(), Mock.Of<IGenericEntityPersister<DbDBMaintenanceLog2>>(),
                Mock.Of<IServiceTracker<DbOServiceTracking2>>(), stateMachine, Mock.Of<IStringHelper>(), context.Object, Mock.Of<IGcapWriterStatusReporter>(),
                new Mock<IGcapManifestPurger>(MockBehavior.Strict).Object, new Mock<IGcapMaintenanceRequestStore>(MockBehavior.Strict).Object, Mock.Of<IAdapterStopTokens>())
            {
                WaitTimeoutForPausingOtherServices = pauseTimeout,
                PauseCheckInterval = TimeSpan.FromMilliseconds(50)
            };
        }
    }
}
