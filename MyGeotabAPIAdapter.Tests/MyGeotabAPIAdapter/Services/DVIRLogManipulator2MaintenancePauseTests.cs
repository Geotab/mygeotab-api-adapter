using Geotab.Checkmate.ObjectModel;
using Moq;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// <see cref="DVIRLogManipulator2"/>'s calls to MyGeotab during database maintenance. The service counts as paused while
    /// a call goes on, and once it has, it stays paused until maintenance ends, after a failed call too, since a failure is
    /// recorded in the adapter database. A DVIRLog read before such a hold may have changed in MyGeotab during it, so it is
    /// read again; a stop starts no further read. A stop during the hold after MyGeotab accepted an update still removes
    /// the update's record, under the grace period, as after a stop right after the write; if it can't, a warning names
    /// the update, and the service ends as a stop. The tests use the real <see cref="BackgroundServiceAwaiter{T}"/> over a
    /// state machine whose state follows its state reasons; they run in the stop tests' collection, alone, so the awaiter's
    /// log lines for this service reach no other test's capture. A batch of queued updates is processed here directly, as
    /// an iteration processes it.
    /// </summary>
    [Collection(nameof(ApiServiceStopTestCollection))]
    public class DVIRLogManipulator2MaintenancePauseTests
    {
        // The awaiter's first check for maintenance, shortened. A call that is to count as paused lasts until the awaiter
        // reports the service paused, however long its checks take on a busy machine.
        static readonly TimeSpan MaintenanceCheckInterval = TimeSpan.FromMilliseconds(100);
        // Longer than the hold's 5-second check interval, with a margin for a busy machine.
        static readonly TimeSpan CompletionTimeout = TimeSpan.FromSeconds(15);

        // Words of the warning logged for an update applied in MyGeotab whose record a stop kept.
        const string AppliedInMyGeotabWarning = "The update was applied in MyGeotab";
        const string DeleteFailureReason = "Reason: InvalidOperationException: Simulated delete failure";
        const string RemarkMadeDuringMaintenance = "Remark made in MyGeotab during maintenance";

        /// <summary>
        /// A harness over the real awaiter, whose first check for maintenance comes after <see cref="MaintenanceCheckInterval"/>,
        /// and a state machine that the test puts into maintenance.
        /// </summary>
        static (DVIRLogManipulator2Harness Harness, ConnectivityStateMachine StateMachine) CreateHarness()
        {
            var stateMachine = new ConnectivityStateMachine();
            var awaiter = new BackgroundServiceAwaiter<DVIRLogManipulator2>(Mock.Of<IPrerequisiteServiceChecker<DbOServiceTracking2>>(), stateMachine)
            {
                PausableWaitMaintenanceCheckInterval = MaintenanceCheckInterval
            };
            return (new DVIRLogManipulator2Harness(awaiter, stateMachine), stateMachine);
        }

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
        /// Lets a call to MyGeotab go on until the real awaiter reports the service paused for database maintenance, so that
        /// the call always ends during the pause.
        /// </summary>
        static async Task UntilPausedAsync(DVIRLogManipulator2Harness harness, string call)
        {
            Assert.True(await BecomesTrueWithinAsync(() => harness.Awaiter.ServiceIsPausedForDatabaseMaintenance, CompletionTimeout), $"The service did not count as paused during the {call}.");
        }

        /// <summary>
        /// Maintenance is in progress while the update's DVIRLog is read, and a remark is added to it in MyGeotab before
        /// maintenance ends. The service is held after the read, writing nothing, then reads the DVIRLog again, and writes
        /// the update to the DVIRLog as it is now, with the remark made meanwhile. Without the read after the hold, the
        /// service would write the DVIRLog it read before maintenance, dropping that remark.
        /// </summary>
        [Fact(Timeout = 60000)]
        public async Task AHoldAfterTheRead_ReadsTheDVIRLogAgain_AndWritesTheUpdateToTheCurrentOne()
        {
            var (harness, stateMachine) = CreateHarness();
            var gets = 0;
            harness.OnGet = async _ =>
            {
                if (Interlocked.Increment(ref gets) == 1)
                {
                    await UntilPausedAsync(harness, "read");
                }
            };
            harness.OnGetResult = (_, dvirLog) =>
            {
                if (Volatile.Read(ref gets) >= 2)
                {
                    dvirLog.DVIRDefects[0].DefectRemarks = new List<DefectRemark> { new() { Remark = RemarkMadeDuringMaintenance } };
                }
            };
            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
            try
            {
                var batch = harness.ProcessBatchAsync(1);
                Assert.True(await BecomesTrueWithinAsync(() => harness.Events.Count != 0, CompletionTimeout), "The read never ended.");
                await Task.Delay(TimeSpan.FromSeconds(1.5), TestContext.Current.CancellationToken);
                Assert.False(batch.IsCompleted, "The service was not held after the read during maintenance.");
                Assert.Equal(1, Volatile.Read(ref gets));
                Assert.Empty(harness.Writes);

                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                var result = await batch.WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken);

                Assert.Equal(1, result.SuccessCount);
                Assert.Equal(["Get:1", "Get:1", "Set:1"], harness.Events);
                var writtenDefect = Assert.Single(harness.WrittenLogs).DVIRDefects.Single();
                Assert.Contains(writtenDefect.DefectRemarks, remark => remark.Remark == RemarkMadeDuringMaintenance);
                Assert.Contains(writtenDefect.DefectRemarks, remark => remark.Remark == harness.Records[0].Remark);
                Assert.Equal([1L], harness.Deletes);
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
            }
        }

        /// <summary>
        /// The read of an update's DVIRLog fails during maintenance, after the service counted as paused. The failure is
        /// recorded in the adapter database only once maintenance ends, exactly once; until then the service is held,
        /// writing nothing. A failed read is not read again after the hold. Passed on at once, the failure would be recorded
        /// during maintenance.
        /// </summary>
        [Fact(Timeout = 60000)]
        public async Task AFailedReadDuringMaintenance_IsRecordedAsFailedOnlyOnceMaintenanceEnds()
        {
            var (harness, stateMachine) = CreateHarness();
            harness.OnGet = async _ =>
            {
                // Fails only once the service counts as paused, so the failure always comes during the pause.
                Assert.True(await BecomesTrueWithinAsync(() => harness.Awaiter.ServiceIsPausedForDatabaseMaintenance, CompletionTimeout), "The service did not count as paused during the read.");
                throw new InvalidOperationException("Simulated MyGeotab failure.");
            };
            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
            try
            {
                var batch = harness.ProcessBatchAsync(1);
                Assert.True(await BecomesTrueWithinAsync(() => harness.Events.Count != 0, CompletionTimeout), "The read never ended.");
                await Task.Delay(TimeSpan.FromSeconds(1.5), TestContext.Current.CancellationToken);
                Assert.False(batch.IsCompleted, "The service was not held after the failed read during maintenance.");
                Assert.Empty(harness.Failures);
                Assert.Empty(harness.Deletes);

                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                var result = await batch.WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken);

                Assert.Equal(1, result.FailureCount);
                Assert.Single(harness.Failures);
                Assert.Equal(["Get:1:fail"], harness.Events);
                Assert.Empty(harness.Writes);
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
            }
        }

        /// <summary>
        /// MyGeotab rejects the write of an update during maintenance, after the service counted as paused. The failure is
        /// recorded in the adapter database only once maintenance ends; until then the service is held, writing nothing.
        /// Passed on at once, the failure would be recorded during maintenance.
        /// </summary>
        [Fact(Timeout = 60000)]
        public async Task AFailedWriteDuringMaintenance_IsRecordedAsFailedOnlyOnceMaintenanceEnds()
        {
            var (harness, stateMachine) = CreateHarness();
            harness.OnSet = async () =>
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
                await UntilPausedAsync(harness, "write");
                throw new InvalidOperationException("Simulated MyGeotab failure.");
            };
            try
            {
                var batch = harness.ProcessBatchAsync(1);
                Assert.True(await BecomesTrueWithinAsync(() => harness.Events.Contains("Set:1:fail"), CompletionTimeout), "The write never ended.");
                await Task.Delay(TimeSpan.FromSeconds(1.5), TestContext.Current.CancellationToken);
                Assert.False(batch.IsCompleted, "The service was not held after the failed write during maintenance.");
                Assert.Empty(harness.Failures);
                Assert.Empty(harness.Deletes);

                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                var result = await batch.WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken);

                Assert.Equal(1, result.FailureCount);
                Assert.Single(harness.Failures);
                Assert.Equal([1L], harness.Deletes);
                Assert.Empty(harness.Writes);
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
            }
        }

        /// <summary>
        /// MyGeotab accepts an update during maintenance, after the service counted as paused, and the adapter stops while
        /// the service is held. The record of the update is not removed during the hold, and is removed at the stop, under
        /// the grace period, so the update is not applied again on the next run: no warning, no failure and no error, and
        /// the service ends as a stop.
        /// </summary>
        [Fact(Timeout = 60000)]
        public async Task AStopDuringTheHoldAfterAnAppliedWrite_RemovesTheRecord_WithoutAWarning()
        {
            var (harness, stateMachine) = CreateHarness();
            harness.OnSet = async () =>
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
                await UntilPausedAsync(harness, "write");
            };
            using var logCapture = new DIGStopLogCapture("*");
            try
            {
                var batch = harness.ProcessBatchAsync(1);
                Assert.True(await BecomesTrueWithinAsync(() => harness.Writes.Count == 1, CompletionTimeout), "MyGeotab never accepted the update.");
                await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
                Assert.False(batch.IsCompleted, "The service was not held after the write during maintenance.");
                Assert.Empty(harness.Deletes);

                harness.AdapterStopTokens.SignalStop();

                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => batch.WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken));
                Assert.Equal([1L], harness.Writes);
                Assert.Equal([1L], harness.Deletes);
                Assert.Empty(harness.QueuedRecords());
                Assert.Empty(harness.Failures);
                Assert.DoesNotContain(logCapture.Events, logEvent => logEvent.Contains(AppliedInMyGeotabWarning, StringComparison.Ordinal));
                ApiServiceStopTests.AssertNoErrorLogged(logCapture.Events);
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
            }
        }

        /// <summary>
        /// As above, but the delete at the stop can't finish: it fails with an error that is neither retried nor a
        /// cancellation, or it is still running when the grace period ends. The record stays queued, one warning names the
        /// update, saying that it was applied in MyGeotab, nothing is recorded as failed, nothing is Fatal, and the service
        /// ends as a stop.
        /// </summary>
        [Theory(Timeout = 60000)]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AStopDuringTheHoldAfterAnAppliedWrite_WithADeleteThatCannotFinish_KeepsTheRecord_WarnsOnce_AndEndsAsAStop(bool theDeleteFails)
        {
            var (harness, stateMachine) = CreateHarness();
            harness.OnSet = async () =>
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
                await UntilPausedAsync(harness, "write");
            };
            var deleteStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            harness.OnDelete = async commandTokenSource =>
            {
                deleteStarted.TrySetResult();
                if (theDeleteFails)
                {
                    throw new InvalidOperationException("Simulated delete failure.");
                }
                await Task.Delay(Timeout.Infinite, commandTokenSource.Token);
            };
            using var logCapture = new DIGStopLogCapture("*");
            try
            {
                var batch = harness.ProcessBatchAsync(1);
                Assert.True(await BecomesTrueWithinAsync(() => harness.Writes.Count == 1, CompletionTimeout), "MyGeotab never accepted the update.");
                await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
                Assert.False(deleteStarted.Task.IsCompleted, "The record was deleted during the hold, while the service counted as paused.");

                harness.AdapterStopTokens.SignalStop();
                if (!theDeleteFails)
                {
                    await deleteStarted.Task.WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken);
                    await Task.Delay(TimeSpan.FromMilliseconds(200), TestContext.Current.CancellationToken);
                    Assert.False(batch.IsCompleted, "The delete ended before the grace period did.");
                    harness.AdapterStopTokens.EndGracePeriod();
                }

                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => batch.WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken));
                Assert.Equal([1L], harness.Writes);
                Assert.Empty(harness.Deletes);
                Assert.Single(harness.QueuedRecords());
                Assert.Empty(harness.Failures);
                var record = harness.Records[0];
                var warning = Assert.Single(logCapture.Events, logEvent => logEvent.Contains(AppliedInMyGeotabWarning, StringComparison.Ordinal));
                Assert.StartsWith("Warn|", warning, StringComparison.Ordinal);
                Assert.Contains($"id {record.id}", warning, StringComparison.Ordinal);
                if (theDeleteFails)
                {
                    Assert.Contains(DeleteFailureReason, warning, StringComparison.Ordinal);
                }
                Assert.DoesNotContain(logCapture.Events, logEvent => logEvent.StartsWith("Fatal|", StringComparison.Ordinal));
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
            }
        }

        /// <summary>
        /// The adapter stops while the service reads an update's DVIRLog during maintenance, after it counted as paused, and
        /// maintenance ends before the read returns, so the read is followed by no hold. The service starts no second read:
        /// the batch ends as a stop, with nothing written and nothing recorded as failed.
        /// </summary>
        [Fact(Timeout = 60000)]
        public async Task AStopDuringAHeldRead_WithMaintenanceEndingFirst_StartsNoSecondRead()
        {
            var (harness, stateMachine) = CreateHarness();
            harness.OnGet = async _ =>
            {
                await UntilPausedAsync(harness, "read");
                harness.AdapterStopTokens.SignalStop();
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
            };
            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
            try
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => harness.ProcessBatchAsync(1).WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken));

                Assert.Equal(["Get:1"], harness.Events);
                Assert.Empty(harness.Writes);
                Assert.Empty(harness.Failures);
                Assert.Single(harness.QueuedRecords());
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
            }
        }
    }
}
