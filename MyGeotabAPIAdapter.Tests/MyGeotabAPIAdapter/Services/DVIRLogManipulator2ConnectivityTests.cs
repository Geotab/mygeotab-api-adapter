using Geotab.Checkmate.ObjectModel;
using Moq;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Exceptions;
using MyGeotabAPIAdapter.Logging;
using MyGeotabAPIAdapter.Services;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// <see cref="DVIRLogManipulator2"/> when MyGeotab can't be reached. An update that can't be written to MyGeotab for that
    /// reason is not a failed update: its record stays queued, with no failure record, and so do the records after it in the
    /// batch. The service alone then waits before it tries again, 30 seconds at first, doubling with each further such
    /// failure up to 10 minutes and never shorter than its interval, and a successful write starts the wait again from 30
    /// seconds. The other services are not paused for it: the write is the adapter's only call to MyGeotab that writes, and
    /// the adapter finds MyGeotab back by a read, so a pause of every service would end at once and come back with the next
    /// write. When MyGeotab can't be reached while the service reads a DVIR log, the adapter waits for MyGeotab to be
    /// reachable again, as for any other service, and this service waits with the others before it tries again. An update
    /// that MyGeotab rejects is still recorded as failed. Before, an update that could not be written because MyGeotab was
    /// unavailable was recorded as failed, and after a failed read the service tried again at once, without end.
    /// </summary>
    [Collection(nameof(ApiServiceStopTestCollection))]
    public class DVIRLogManipulator2ConnectivityTests
    {
        static readonly TimeSpan CompletionTimeout = TimeSpan.FromSeconds(10);

        // How long the service may take to end once the adapter stops, as in ApiServiceStopTests.
        static readonly TimeSpan PromptStopLimit = TimeSpan.FromSeconds(2);

        // Words that say an update was applied in MyGeotab, in a message or in a failure record's reason.
        const string AppliedInMyGeotab = "applied in MyGeotab";

        // The start of the failure message of an update whose write MyGeotab rejected.
        const string SetFailurePrefix = "TYPE: [InvalidOperationException]; MESSAGE [MyGeotab Exception encountered on Set<DVIRLog> call.]";

        // The server error inside the simulated loss of connectivity.
        const string DatabaseUnavailableMessage = "Database 'database' is unavailable.";

        /// <summary>
        /// The exception the MyGeotab API helper throws when MyGeotab reports its database unavailable on a Set: a
        /// <see cref="MyGeotabConnectionException"/> wrapping the server's error.
        /// </summary>
        static MyGeotabConnectionException SetConnectivityLoss() =>
            new("An exception occurred while attempting to get data from the Geotab API via CallAsync (Set).", new Exception(DatabaseUnavailableMessage));

        /// <summary>
        /// The exception the MyGeotab API helper throws when MyGeotab can't be reached on a Get.
        /// </summary>
        static MyGeotabConnectionException GetConnectivityLoss() =>
            new("An exception occurred while attempting to get data from the Geotab API via CallAsync (Get).", new Exception(DatabaseUnavailableMessage));

        /// <summary>
        /// MyGeotab reports its database unavailable when the second of three updates is written. The first stays applied,
        /// the second and third stay queued, nothing is recorded as failed and nothing more is read from MyGeotab in that
        /// batch. A warning names the update kept, gives the server's error, the batch's counts so far and the wait before
        /// the next try, and says nothing about an update applied in MyGeotab; nothing is logged as an error. Before, the
        /// second update was recorded as failed and removed from the queue, and the third was processed.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task AMyGeotabOutageOnTheWriteOfAnUpdate_KeepsItAndTheRestOfTheBatchQueued_AndRecordsNoFailure()
        {
            var harness = new DVIRLogManipulator2Harness();
            var outage = SetConnectivityLoss();
            harness.OnSetFor = id => id == 2 ? throw outage : Task.CompletedTask;
            using var logCapture = new DIGStopLogCapture("*");

            var exception = await Record.ExceptionAsync(() => harness.ProcessBatchAsync(3).WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken));

            Assert.NotNull(exception);
            Assert.Same(outage, exception.InnerException);
            Assert.Equal([1L], harness.Writes);
            Assert.Equal([1L], harness.Deletes);
            Assert.Empty(harness.Failures);
            Assert.Empty(harness.FailureReasons);
            Assert.Equal(["Get:1", "Set:1", "Get:2", "Set:2:fail"], harness.Events);
            var record = harness.Records[1];
            Assert.Contains(logCapture.Events, logEvent => logEvent.StartsWith("Warn|", StringComparison.Ordinal)
                && logEvent.Contains($"id {record.id}", StringComparison.Ordinal) && logEvent.Contains(record.DVIRLogId.ToString(), StringComparison.Ordinal)
                && logEvent.Contains("stays in upd_DVIRDefectUpdates2", StringComparison.Ordinal)
                && logEvent.Contains("Of the 3 records in this batch, 1 were successfully processed, 0 failed and 2 stay queued", StringComparison.Ordinal)
                && logEvent.Contains("tries again in 30 seconds", StringComparison.Ordinal)
                && logEvent.Contains(DatabaseUnavailableMessage[..^1], StringComparison.Ordinal));
            Assert.DoesNotContain(logCapture.Events, logEvent => logEvent.Contains(AppliedInMyGeotab, StringComparison.Ordinal));
            ApiServiceStopTests.AssertNoErrorLogged(logCapture.Events);
        }

        /// <summary>
        /// After the outage of the test above, MyGeotab is reachable again, and the next batch applies the two updates kept,
        /// each once, and records nothing as failed. Before, the update written during the outage had been recorded as failed
        /// and was never applied.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task UpdatesKeptByAMyGeotabOutageOnTheWrite_AreAppliedOnce_WhenMyGeotabIsReachableAgain()
        {
            var harness = new DVIRLogManipulator2Harness();
            var outageLasts = true;
            harness.OnSetFor = id => id == 2 && Volatile.Read(ref outageLasts) ? throw SetConnectivityLoss() : Task.CompletedTask;
            await Record.ExceptionAsync(() => harness.ProcessBatchAsync(3).WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken));
            Volatile.Write(ref outageLasts, false);

            var result = await harness.ReprocessBatchAsync().WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken);

            Assert.Equal(2, result.SuccessCount);
            Assert.Equal(0, result.FailureCount);
            Assert.Equal([1L, 2L, 3L], harness.Writes);
            Assert.Equal([1L, 2L, 3L], harness.Deletes);
            Assert.Empty(harness.Failures);
        }

        /// <summary>
        /// The service's loop, with one update queued, whose first write meets a MyGeotab outage. The update stays queued,
        /// the service waits 30 seconds and then applies it once; nothing is handed to the state machine, so no other
        /// service pauses, and nothing is logged as an error or recorded as failed. Before each batch the service checks
        /// whether it must wait for connectivity to be restored. Before, the update was recorded as failed at once, and the
        /// service never checked for a loss of connectivity.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task TheServiceLoop_AfterAMyGeotabOutageOnTheWrite_WaitsItsOwnBackOff_WithoutTheStateMachine_AndThenAppliesTheUpdateOnce()
        {
            var harness = new DVIRLogManipulator2Harness();
            var stateMachine = (RecordingStateMachine)harness.StateMachine;
            var setCalls = 0;
            harness.OnSet = () => Interlocked.Increment(ref setCalls) == 1 ? throw SetConnectivityLoss() : Task.CompletedTask;
            using var stopping = new CancellationTokenSource();
            harness.Awaiter.OnWait = (wait, _) => wait == 2 ? stopping.CancelAsync() : Task.CompletedTask;
            harness.AddRecords(1);
            using var logCapture = new DIGStopLogCapture("*");

            await harness.StartExecuteAsync(stopping.Token).WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken);

            Assert.Equal(["ConnectivityWait", "Get:1", "Set:1:fail", "Wait:30s", "ConnectivityWait", "Get:1", "Set:1", "ConnectivityWait", "Wait:0s"], harness.Events);
            Assert.Empty(stateMachine.HandledExceptions);
            Assert.Equal([1L], harness.Writes);
            Assert.Equal([1L], harness.Deletes);
            Assert.Empty(harness.Failures);
            ApiServiceStopTests.AssertNoErrorLogged(logCapture.Events);
        }

        /// <summary>
        /// The service's loop, with one update queued, whose first read of its DVIR log meets a MyGeotab outage. The
        /// exception goes to the state machine at Error level, which pauses the services until MyGeotab is reachable again,
        /// and the service waits for connectivity to be restored before its next batch, which applies the update once.
        /// Before, the service never waited for connectivity to be restored, so it tried again at once, for as long as the
        /// outage lasted.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task TheServiceLoop_AfterAMyGeotabOutageOnTheRead_HandsItToTheStateMachine_AndWaitsForConnectivityBeforeTryingAgain()
        {
            var harness = new DVIRLogManipulator2Harness();
            var stateMachine = (RecordingStateMachine)harness.StateMachine;
            var getCalls = 0;
            harness.OnGet = _ => Interlocked.Increment(ref getCalls) == 1 ? throw GetConnectivityLoss() : Task.CompletedTask;
            using var stopping = new CancellationTokenSource();
            harness.Awaiter.OnWait = (wait, _) => wait == 1 ? stopping.CancelAsync() : Task.CompletedTask;
            harness.AddRecords(1);
            using var logCapture = new DIGStopLogCapture("*");

            await harness.StartExecuteAsync(stopping.Token).WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken);

            Assert.Equal(["ConnectivityWait", "Get:1:fail", "ConnectivityWait", "Get:1", "Set:1", "ConnectivityWait", "Wait:0s"], harness.Events);
            Assert.IsType<MyGeotabConnectionException>(Assert.Single(stateMachine.HandledExceptions));
            Assert.Equal([NLogLogLevelName.Error], stateMachine.HandledLogLevels);
            Assert.Equal([1L], harness.Writes);
            Assert.Equal([1L], harness.Deletes);
            Assert.Empty(harness.Failures);
            Assert.DoesNotContain(logCapture.Events, logEvent => logEvent.StartsWith("Fatal|", StringComparison.Ordinal));
        }

        /// <summary>
        /// As the test above, with the adapter's own awaiter, over a state machine that reports MyGeotab unavailable once the
        /// read's exception reaches it: the service reads MyGeotab no more until MyGeotab is reachable again, and then
        /// applies the update once. Before, it read MyGeotab again at once.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task TheServiceLoop_AfterAMyGeotabOutageOnTheRead_ReadsMyGeotabNoMoreUntilItIsReachableAgain()
        {
            var stateMachine = new ConnectivityStateMachine { LoseMyGeotabOnConnectionException = true };
            var awaiter = new BackgroundServiceAwaiter<DVIRLogManipulator2>(Mock.Of<IPrerequisiteServiceChecker<DbOServiceTracking2>>(), stateMachine);
            var harness = new DVIRLogManipulator2Harness(awaiter, stateMachine);
            var getCalls = 0;
            harness.OnGet = _ => Interlocked.Increment(ref getCalls) == 1 ? throw GetConnectivityLoss() : Task.CompletedTask;
            using var stopping = new CancellationTokenSource();
            // The first interval wait follows the batch that finds the queue empty: end the run there.
            harness.Awaiter.OnWait = (_, _) => stopping.CancelAsync();
            harness.AddRecords(1);

            var run = harness.StartExecuteAsync(stopping.Token);
            try
            {
                Assert.True(await WaitUntilAsync(() => stateMachine.CurrentState == State.Waiting, CompletionTimeout), "The read's loss of connectivity never reached the state machine.");
                await Task.Delay(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken);
                Assert.Equal(1, Volatile.Read(ref getCalls));

                stateMachine.SetStateReason(StateReason.MyGeotabNotAvailable, false);

                await run.WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken);
                Assert.Equal(2, Volatile.Read(ref getCalls));
                Assert.Equal([1L], harness.Writes);
                Assert.Equal([1L], harness.Deletes);
                Assert.Empty(harness.Failures);
            }
            finally
            {
                await stopping.CancelAsync();
                await Task.WhenAny(run, Task.Delay(CompletionTimeout, TestContext.Current.CancellationToken));
            }
        }

        /// <summary>
        /// Writes that meet a MyGeotab outage one after another: the service's wait before it tries again is 30 seconds, then
        /// doubles with each further outage, up to 10 minutes, and a successful write starts it again from 30 seconds. No
        /// update is recorded as failed, and nothing goes to the state machine.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ConsecutiveMyGeotabOutagesOnTheWrite_DoubleTheBackOff_UpToTenMinutes_AndASuccessfulWriteResetsIt()
        {
            var harness = new DVIRLogManipulator2Harness();
            var stateMachine = (RecordingStateMachine)harness.StateMachine;
            // The first update's first seven writes and the second update's first write meet the outage.
            var setCalls = 0;
            harness.OnSet = () =>
            {
                var call = Interlocked.Increment(ref setCalls);
                return call <= 7 || call == 9 ? throw SetConnectivityLoss() : Task.CompletedTask;
            };
            using var stopping = new CancellationTokenSource();
            harness.Awaiter.OnWait = (wait, _) => wait == 9 ? stopping.CancelAsync() : Task.CompletedTask;
            harness.AddRecords(2);

            await harness.StartExecuteAsync(stopping.Token).WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken);

            Assert.Equal(["Wait:30s", "Wait:60s", "Wait:120s", "Wait:240s", "Wait:480s", "Wait:600s", "Wait:600s", "Wait:30s", "Wait:0s"],
                harness.Events.Where(logEvent => logEvent.StartsWith("Wait:", StringComparison.Ordinal)));
            Assert.Empty(stateMachine.HandledExceptions);
            Assert.Equal([1L, 2L], harness.Writes);
            Assert.Equal([1L, 2L], harness.Deletes);
            Assert.Empty(harness.Failures);
        }

        /// <summary>
        /// The service's wait after a MyGeotab outage on the write is never shorter than its configured interval.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task TheBackOffAfterAMyGeotabOutageOnTheWrite_IsNeverShorterThanTheServicesInterval()
        {
            var harness = new DVIRLogManipulator2Harness(intervalSeconds: 90);
            var setCalls = 0;
            harness.OnSet = () => Interlocked.Increment(ref setCalls) <= 3 ? throw SetConnectivityLoss() : Task.CompletedTask;
            using var stopping = new CancellationTokenSource();
            harness.Awaiter.OnWait = (wait, _) => wait == 4 ? stopping.CancelAsync() : Task.CompletedTask;
            harness.AddRecords(1);

            await harness.StartExecuteAsync(stopping.Token).WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken);

            Assert.Equal(["Wait:90s", "Wait:90s", "Wait:120s", "Wait:90s"], harness.Events.Where(logEvent => logEvent.StartsWith("Wait:", StringComparison.Ordinal)));
            Assert.Equal([1L], harness.Writes);
        }

        /// <summary>
        /// A long run of writes that meet a MyGeotab outage (hours of them): the service's wait before it tries again stays at
        /// 10 minutes, and does not overflow into a negative wait that would fall back to the service's interval.
        /// </summary>
        [Theory(Timeout = 30000)]
        [InlineData(27)]
        [InlineData(39)]
        public async Task ALongRunOfMyGeotabOutagesOnTheWrite_KeepsTheBackOffAtTenMinutes(int failuresBefore)
        {
            var harness = new DVIRLogManipulator2Harness();
            ApiServiceStopTests.SetField(harness.Manipulator, "consecutiveMyGeotabWriteConnectivityFailures", failuresBefore);
            harness.OnSet = () => throw SetConnectivityLoss();
            using var stopping = new CancellationTokenSource();
            harness.Awaiter.OnWait = (wait, _) => wait == 1 ? stopping.CancelAsync() : Task.CompletedTask;
            harness.AddRecords(1);

            await harness.StartExecuteAsync(stopping.Token).WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken);

            Assert.Equal(["Wait:600s"], harness.Events.Where(logEvent => logEvent.StartsWith("Wait:", StringComparison.Ordinal)));
            Assert.Empty(harness.Failures);
        }

        /// <summary>
        /// The adapter stops while the service waits, with the adapter's own awaiter, before it tries again a write that met a
        /// MyGeotab outage: the service ends within moments, not after the 30-second wait, without writing to MyGeotab
        /// again, and the update stays queued, with no failure record.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task AStopDuringTheBackOffAfterAMyGeotabOutageOnTheWrite_EndsTheServicePromptly_AndKeepsTheUpdateQueued()
        {
            var stateMachine = new RecordingStateMachine();
            var awaiter = new BackgroundServiceAwaiter<DVIRLogManipulator2>(Mock.Of<IPrerequisiteServiceChecker<DbOServiceTracking2>>(), stateMachine);
            var harness = new DVIRLogManipulator2Harness(awaiter, stateMachine, intervalSeconds: 5);
            harness.OnSet = () => throw SetConnectivityLoss();
            var backOffStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            harness.Awaiter.OnWait = (_, delay) =>
            {
                if (delay == TimeSpan.FromSeconds(30))
                {
                    backOffStarted.TrySetResult();
                }
                return Task.CompletedTask;
            };
            using var stopping = new CancellationTokenSource();
            harness.AddRecords(1);

            var run = harness.StartExecuteAsync(stopping.Token);
            try
            {
                await Task.WhenAny(backOffStarted.Task, Task.Delay(CompletionTimeout, TestContext.Current.CancellationToken));
                Assert.True(backOffStarted.Task.IsCompleted, $"The service never began a 30-second wait after the outage. Events: {string.Join(", ", harness.Events)}");
                await Task.Delay(TimeSpan.FromMilliseconds(250), TestContext.Current.CancellationToken);

                harness.AdapterStopTokens.SignalStop();

#pragma warning disable VSTHRD003 // Avoid awaiting foreign Tasks: the service's own task, awaited only to see whether it ends in time.
                await Task.WhenAny(run, Task.Delay(PromptStopLimit, TestContext.Current.CancellationToken));
#pragma warning restore VSTHRD003 // Avoid awaiting foreign Tasks
                Assert.True(run.IsCompleted, $"The service was still running {PromptStopLimit.TotalSeconds:0} seconds after the adapter's stop signal: its wait went on.");
                Assert.False(run.IsFaulted, $"The service ended faulted: {run.Exception?.GetBaseException().Message}");
                Assert.Equal(["Set:1:fail"], harness.Events.Where(logEvent => logEvent.StartsWith("Set:", StringComparison.Ordinal)));
                Assert.Empty(harness.Deletes);
                Assert.Empty(harness.Failures);
            }
            finally
            {
                await stopping.CancelAsync();
                await Task.WhenAny(run, Task.Delay(CompletionTimeout, TestContext.Current.CancellationToken));
            }
        }

        /// <summary>
        /// The adapter stops while the service, with the adapter's own awaiter, waits for MyGeotab to be reachable again: the
        /// wait ends at the adapter's stop signal, before the host reaches this service's own stop, and the service ends
        /// cancelled within moments, without reading its queue. Before, the service never waited for connectivity to be
        /// restored, and read its queue at once.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task AStopDuringTheWaitForConnectivity_EndsTheServiceCanceledPromptly_WithoutReadingTheQueue()
        {
            var stateMachine = new ConnectivityStateMachine();
            stateMachine.SetStateReason(StateReason.MyGeotabNotAvailable, true);
            var awaiter = new BackgroundServiceAwaiter<DVIRLogManipulator2>(Mock.Of<IPrerequisiteServiceChecker<DbOServiceTracking2>>(), stateMachine);
            var harness = new DVIRLogManipulator2Harness(awaiter, stateMachine);
            using var stopping = new CancellationTokenSource();
            harness.AddRecords(1);

            var run = harness.StartExecuteAsync(stopping.Token);
            try
            {
                Assert.True(await WaitUntilAsync(() => harness.Events.Contains("ConnectivityWait"), TimeSpan.FromSeconds(5)), $"The service never waited for connectivity to be restored; it read its queue {harness.QueueReads} time(s).");
                await Task.Delay(TimeSpan.FromMilliseconds(250), TestContext.Current.CancellationToken);

                harness.AdapterStopTokens.SignalStop();

                await ApiServiceStopTests.AssertEndsCanceledAsync(run);
                Assert.Equal(0, harness.QueueReads);
            }
            finally
            {
                await stopping.CancelAsync();
                await Task.WhenAny(run, Task.Delay(CompletionTimeout, TestContext.Current.CancellationToken));
            }
        }

        /// <summary>
        /// MyGeotab reports an update a duplicate: the update is recorded as failed, as before, with the same failure message,
        /// and its record removed. Retrying it would get the same answer.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ADuplicateReportedOnTheWrite_IsStillRecordedAsFailed()
        {
            var harness = new DVIRLogManipulator2Harness();
            harness.OnSet = () => throw new DuplicateException();

            var exception = await Record.ExceptionAsync(() => harness.ProcessBatchAsync(1).WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken));

            Assert.Null(exception);
            Assert.Single(harness.Failures);
            var failureReason = Assert.Single(harness.FailureReasons);
            Assert.StartsWith(SetFailurePrefix, failureReason, StringComparison.Ordinal);
            Assert.Contains(nameof(DuplicateException), failureReason, StringComparison.Ordinal);
            Assert.Equal([1L], harness.Deletes);
            Assert.Empty(harness.Writes);
        }

        /// <summary>
        /// MyGeotab rejects an update as invalid (the MyGeotab API helper passes the server's rejection on as itself): the
        /// update is recorded as failed, as before, with the same failure message, and its record removed.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ARejectionOfTheWriteAsInvalid_IsStillRecordedAsFailed()
        {
            var harness = new DVIRLogManipulator2Harness();
            harness.OnSet = () => throw new ArgumentException("Simulated server rejection.");

            var exception = await Record.ExceptionAsync(() => harness.ProcessBatchAsync(1).WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken));

            Assert.Null(exception);
            Assert.Single(harness.Failures);
            var failureReason = Assert.Single(harness.FailureReasons);
            Assert.StartsWith(SetFailurePrefix, failureReason, StringComparison.Ordinal);
            Assert.Contains(nameof(ArgumentException), failureReason, StringComparison.Ordinal);
            Assert.Equal([1L], harness.Deletes);
            Assert.Empty(harness.Writes);
        }

        /// <summary>
        /// With the real MyGeotab API helper, over a simulated MyGeotab server that finds the update's DVIR log and then
        /// answers its write with DbUnavailableException: the update stays queued, with no failure record, and the write is
        /// sent once. Before, it was recorded as failed.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task WithTheRealMyGeotabAPIHelper_ADatabaseUnavailableReplyToTheWrite_KeepsTheUpdateQueued()
        {
            var server = new FakeMyGeotabServer();
            var harness = new DVIRLogManipulator2Harness(myGeotabAPIHelper: server.CreateHelper());
            harness.AddRecords(1);
            var record = harness.Records[0];
            server
                .Reply("Get", FakeMyGeotabServer.Result("[{\"id\":\"" + Id.Create(record.DVIRLogId) + "\",\"dVIRDefects\":[{\"id\":\"" + Id.Create(record.DVIRDefectId) + "\"}]}]"))
                .Reply("Set", FakeMyGeotabServer.Error("DbUnavailableException", DatabaseUnavailableMessage));

            var exception = await Record.ExceptionAsync(() => harness.ReprocessBatchAsync().WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken));

            Assert.True(exception?.InnerException is MyGeotabConnectionException, $"The batch did not end on a loss of connectivity to MyGeotab. Exception: {exception?.GetType().Name ?? "none"}. Failure reasons: {string.Join(" | ", harness.FailureReasons)}");
            Assert.Empty(harness.Failures);
            Assert.Empty(harness.FailureReasons);
            Assert.Empty(harness.Deletes);
            Assert.Equal(1, server.RequestCountFor("Set"));
        }

        /// <summary>
        /// Waits until <paramref name="condition"/> holds, checking every 20 milliseconds, for at most <paramref name="timeout"/>.
        /// Returns whether it held.
        /// </summary>
        static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (!condition())
            {
                if (DateTime.UtcNow > deadline)
                {
                    return false;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(20), TestContext.Current.CancellationToken);
            }
            return true;
        }
    }
}
