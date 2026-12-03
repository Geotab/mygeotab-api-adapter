using Geotab.Checkmate.ObjectModel;
using Moq;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.EntityMappers;
using MyGeotabAPIAdapter.Database.EntityPersisters;
using MyGeotabAPIAdapter.Database.Models;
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
using Xunit;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// <see cref="DVIRLogManipulator2"/> at a stop, and when an update fails, with or without a stop. It writes DVIR updates
    /// to MyGeotab, and only the delete of an update's queue record tracks that MyGeotab accepted it, so a stop must start no
    /// MyGeotab write, must record no update as failed, and must give the delete of an update already written the grace
    /// period after the stop (<see cref="IAdapterStopTokens.Grace"/>) to finish. A delete that can't finish within it keeps
    /// the record, and a warning names the update. Without a stop, a failed update is recorded as failed, and only one that
    /// MyGeotab accepted is said to have been applied in MyGeotab. A batch of queued updates is processed here directly, as
    /// an iteration processes it.
    /// </summary>
    [Collection(nameof(ApiServiceStopTestCollection))]
    public class DVIRLogManipulator2StopTests
    {
        static readonly TimeSpan CompletionTimeout = TimeSpan.FromSeconds(10);

        // Words of the warning logged for an update applied in MyGeotab whose record a stop kept.
        const string AppliedInMyGeotabWarning = "The update was applied in MyGeotab";

        // Words that say an update was applied in MyGeotab, in a message or in a failure record's reason.
        const string AppliedInMyGeotab = "applied in MyGeotab";

        // Words of the warning that says an update applied in MyGeotab was recorded as failed, and of the reason the warnings
        // give for the simulated failure of the first delete.
        const string RecordedAsFailedWarning = "so it is recorded in fail_DVIRDefectUpdateFailures2";
        const string DeleteFailureReason = "Reason: InvalidOperationException: Simulated delete failure";

        /// <summary>
        /// The adapter stops while MyGeotab applies the first of two updates. The first update's record is deleted, as its
        /// delete runs under the grace token; the second update is never written to MyGeotab, its record stays queued, and
        /// nothing is recorded as failed, warned about or logged as an error. Without the stop checks, the second update was
        /// written to MyGeotab after the stop.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task AStopBetweenRecords_StartsNoFurtherMyGeotabWrite_AndRecordsNoFailure()
        {
            var harness = new DVIRLogManipulator2Harness();
            harness.OnSet = () =>
            {
                harness.AdapterStopTokens.SignalStop();
                return Task.CompletedTask;
            };
            using var logCapture = new DIGStopLogCapture("*");

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => harness.ProcessBatchAsync(2).WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken));

            Assert.Equal([1L], harness.Writes);
            Assert.Equal([1L], harness.Deletes);
            Assert.Empty(harness.Failures);
            Assert.DoesNotContain(logCapture.Events, logEvent => logEvent.Contains(AppliedInMyGeotabWarning, StringComparison.Ordinal));
            ApiServiceStopTests.AssertNoErrorLogged(logCapture.Events);
        }

        /// <summary>
        /// The adapter stops while MyGeotab applies an update, and the delete of its record is held until the grace period
        /// ends. The delete is then cancelled: the record stays queued, nothing is recorded as failed or logged as an error,
        /// and a warning names the update, its DVIRLog and its DVIRDefect, saying that it was applied in MyGeotab. Given the
        /// service's stopping token, as before, the delete waited for the host to reach this service's stop.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task AStopAfterTheMyGeotabWrite_WithTheDeleteHeldPastTheGracePeriod_KeepsTheRecord_AndWarns()
        {
            var harness = new DVIRLogManipulator2Harness();
            var deleteStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            harness.OnSet = () =>
            {
                harness.AdapterStopTokens.SignalStop();
                return Task.CompletedTask;
            };
            harness.OnDelete = async commandTokenSource =>
            {
                deleteStarted.TrySetResult();
                await Task.Delay(Timeout.Infinite, commandTokenSource.Token);
            };
            using var logCapture = new DIGStopLogCapture("*");

            var batch = harness.ProcessBatchAsync(1);
            await Task.WhenAny(deleteStarted.Task, batch, Task.Delay(CompletionTimeout, TestContext.Current.CancellationToken));
            Assert.True(deleteStarted.Task.IsCompleted, "The delete of the update's record never started after the stop.");
            await Task.Delay(TimeSpan.FromMilliseconds(200), TestContext.Current.CancellationToken);
            Assert.False(batch.IsCompleted, "The delete ended before the grace period did.");
            harness.AdapterStopTokens.EndGracePeriod();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => batch.WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken));

            Assert.Equal([1L], harness.Writes);
            Assert.Empty(harness.Deletes);
            Assert.Empty(harness.Failures);
            var record = harness.Records[0];
            Assert.Contains(logCapture.Events, logEvent => logEvent.StartsWith("Warn|", StringComparison.Ordinal) && logEvent.Contains(AppliedInMyGeotabWarning, StringComparison.Ordinal)
                && logEvent.Contains($"id {record.id}", StringComparison.Ordinal) && logEvent.Contains(record.DVIRLogId.ToString(), StringComparison.Ordinal) && logEvent.Contains(record.DVIRDefectId.ToString(), StringComparison.Ordinal));
            ApiServiceStopTests.AssertNoErrorLogged(logCapture.Events);
        }

        /// <summary>
        /// The adapter stops while MyGeotab applies an update, and the delete of its record finishes within the grace period:
        /// the record is removed, the update counts as processed, and there is no warning and no failure. Given the stop
        /// token, the delete would never start, and the update would be applied again on the next run.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task AStopAfterTheMyGeotabWrite_WithADeleteThatFinishesWithinTheGracePeriod_RemovesTheRecord()
        {
            var harness = new DVIRLogManipulator2Harness();
            harness.OnSet = () =>
            {
                harness.AdapterStopTokens.SignalStop();
                return Task.CompletedTask;
            };
            harness.OnDelete = commandTokenSource => Task.Delay(TimeSpan.FromMilliseconds(200), commandTokenSource.Token);
            using var logCapture = new DIGStopLogCapture("*");

            var exception = await Record.ExceptionAsync(() => harness.ProcessBatchAsync(1).WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken));

            Assert.Null(exception);
            Assert.Equal([1L], harness.Writes);
            Assert.Equal([1L], harness.Deletes);
            Assert.Empty(harness.Failures);
            Assert.DoesNotContain(logCapture.Events, logEvent => logEvent.Contains(AppliedInMyGeotabWarning, StringComparison.Ordinal));
            ApiServiceStopTests.AssertNoErrorLogged(logCapture.Events);
        }

        /// <summary>
        /// The adapter stops while MyGeotab applies an update, and the delete of its record then fails with an error that is
        /// neither retried nor a cancellation. Nothing is recorded as failed: the record stays queued, a warning names the
        /// update, its DVIRLog and its DVIRDefect, saying that it was applied in MyGeotab, and the service ends as a stop, with
        /// no Fatal error (which would end the process). Before, the record was kept and nothing named it.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task AStopAfterTheMyGeotabWrite_WithADeleteThatFails_RecordsNoFailure_KeepsTheRecord_AndWarns()
        {
            var harness = new DVIRLogManipulator2Harness();
            harness.OnSet = () =>
            {
                harness.AdapterStopTokens.SignalStop();
                return Task.CompletedTask;
            };
            // Only the first delete fails, so that a failure record's write, which deletes the record too, would succeed.
            var deleteCalls = 0;
            harness.OnDelete = _ => Interlocked.Increment(ref deleteCalls) == 1 ? throw new InvalidOperationException("Simulated delete failure.") : Task.CompletedTask;
            using var logCapture = new DIGStopLogCapture("*");

            var exception = await Record.ExceptionAsync(() => harness.ProcessBatchAsync(1).WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken));

            // The service ends as a stop: a cancellation, which it rethrows as itself.
            var cancellation = Assert.IsType<OperationCanceledException>(exception);
            Assert.IsType<InvalidOperationException>(cancellation.InnerException);
            Assert.Equal([1L], harness.Writes);
            Assert.Empty(harness.Deletes);
            Assert.Empty(harness.Failures);
            Assert.Empty(harness.FailureReasons);
            var record = harness.Records[0];
            // The warning gives the delete's error as its reason, without doubling the period that ends the error's message.
            Assert.Contains(logCapture.Events, logEvent => logEvent.StartsWith("Warn|", StringComparison.Ordinal) && logEvent.Contains(AppliedInMyGeotabWarning, StringComparison.Ordinal)
                && logEvent.Contains($"id {record.id}", StringComparison.Ordinal) && logEvent.Contains(record.DVIRLogId.ToString(), StringComparison.Ordinal) && logEvent.Contains(record.DVIRDefectId.ToString(), StringComparison.Ordinal)
                && logEvent.Contains(DeleteFailureReason, StringComparison.Ordinal) && !logEvent.Contains("Simulated delete failure..", StringComparison.Ordinal));
            // The delete's own failure is still logged as an error where it happens; nothing is Fatal.
            Assert.DoesNotContain(logCapture.Events, logEvent => logEvent.StartsWith("Fatal|", StringComparison.Ordinal));
        }

        /// <summary>
        /// MyGeotab applies an update without a stop, and the delete of its record then fails with an error that is neither
        /// retried nor a cancellation. The update is recorded as failed, as any other failure is, with a failure message that
        /// says it was applied in MyGeotab, and the failure record's write removes the record. A warning names the update, its
        /// DVIRLog and its DVIRDefect; nothing is thrown and nothing is Fatal, so the service carries on. Before, the failure
        /// message gave only the delete's error, which read as if the update had not been applied; with the first fix for a
        /// stop, the failure was rethrown, which ended the process and applied the update again on the next run.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ADeleteThatFailsAfterTheMyGeotabWrite_WithoutAStop_RecordsAFailureSayingItWasApplied_AndRemovesTheRecord()
        {
            var harness = new DVIRLogManipulator2Harness();
            // Only the first delete fails, so that the failure record's write, which deletes the record too, succeeds.
            var deleteCalls = 0;
            harness.OnDelete = _ => Interlocked.Increment(ref deleteCalls) == 1 ? throw new InvalidOperationException("Simulated delete failure.") : Task.CompletedTask;
            using var logCapture = new DIGStopLogCapture("*");

            var batch = harness.ProcessBatchAsync(1);
            var exception = await Record.ExceptionAsync(() => batch.WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken));

            Assert.Null(exception);
            // The update counts as failed, not processed.
            var result = await batch;
            Assert.Equal(1, result.FailureCount);
            Assert.Equal(0, result.SuccessCount);
            Assert.Equal([1L], harness.Writes);
            Assert.Equal([1L], harness.Deletes);
            Assert.Single(harness.Failures);
            Assert.Contains(AppliedInMyGeotab, Assert.Single(harness.FailureReasons), StringComparison.Ordinal);
            var record = harness.Records[0];
            Assert.Contains(logCapture.Events, logEvent => logEvent.StartsWith("Warn|", StringComparison.Ordinal) && logEvent.Contains(AppliedInMyGeotabWarning, StringComparison.Ordinal)
                && logEvent.Contains($"id {record.id}", StringComparison.Ordinal) && logEvent.Contains(record.DVIRLogId.ToString(), StringComparison.Ordinal) && logEvent.Contains(record.DVIRDefectId.ToString(), StringComparison.Ordinal));
            // The delete's own failure is still logged as an error where it happens; nothing is Fatal.
            Assert.DoesNotContain(logCapture.Events, logEvent => logEvent.StartsWith("Fatal|", StringComparison.Ordinal));
        }

        /// <summary>
        /// MyGeotab applies an update without a stop, and every delete of its record then fails with an error that is neither
        /// retried nor a cancellation, so the failure record's write, which deletes the same record, fails too and is rolled
        /// back. The record stays queued, the failure escapes, so that the service stops, and an error names the update, its
        /// DVIRLog and its DVIRDefect, saying that its record could be neither removed nor recorded as failed. No warning says
        /// that it was recorded as failed. Before, that warning was logged before the failure record's write, which then
        /// failed.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ADeleteThatAlwaysFailsAfterTheMyGeotabWrite_WithoutAStop_KeepsTheRecord_AndSaysItIsNotRecordedAsFailed()
        {
            var harness = new DVIRLogManipulator2Harness();
            harness.OnDelete = _ => throw new InvalidOperationException("Simulated lasting delete failure.");
            using var logCapture = new DIGStopLogCapture("*");

            var exception = await Record.ExceptionAsync(() => harness.ProcessBatchAsync(1).WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken));

            Assert.IsType<InvalidOperationException>(exception);
            Assert.Equal([1L], harness.Writes);
            // No delete committed: neither the record's own nor the one in the failure record's transaction, which was rolled
            // back with the failure record it inserted.
            Assert.Empty(harness.Deletes);
            var record = harness.Records[0];
            Assert.Contains(logCapture.Events, logEvent => logEvent.StartsWith("Error|", StringComparison.Ordinal) && logEvent.Contains("neither removed nor recorded", StringComparison.Ordinal)
                && logEvent.Contains($"id {record.id}", StringComparison.Ordinal) && logEvent.Contains(record.DVIRLogId.ToString(), StringComparison.Ordinal) && logEvent.Contains(record.DVIRDefectId.ToString(), StringComparison.Ordinal));
            Assert.DoesNotContain(logCapture.Events, logEvent => logEvent.StartsWith("Warn|", StringComparison.Ordinal) && logEvent.Contains(RecordedAsFailedWarning, StringComparison.Ordinal));
        }

        /// <summary>
        /// MyGeotab applies an update without a stop, the delete of its record fails, and the adapter begins to stop while the
        /// failure record's write is under way, and that write then fails, with an error the policy retries (whose retries end
        /// at the stop) or with one it doesn't. Either way the write is rolled back: the service ends as a stop, the record
        /// stays queued, the stop's warning names the update with the delete's error as its reason, and nothing is Fatal. No
        /// warning says that it was recorded as failed, and no error says that the service will stop. Before, that warning was
        /// logged before the write, and the stop's warning was not; and an error not retried ended in a Fatal error.
        /// </summary>
        [Theory(Timeout = 30000)]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AStopDuringTheFailureRecordWrite_AfterTheMyGeotabWrite_EndsAsAStop_KeepsTheRecord_AndWarns(bool theWriteFailsWithARetriedError)
        {
            var harness = new DVIRLogManipulator2Harness();
            var deleteCalls = 0;
            harness.OnDelete = _ =>
            {
                if (Interlocked.Increment(ref deleteCalls) == 1)
                {
                    throw new InvalidOperationException("Simulated delete failure.");
                }
                // The failure record's write: the adapter begins to stop, and the write fails with an error the policy retries, or with one it doesn't.
                harness.AdapterStopTokens.SignalStop();
                throw new InvalidOperationException(theWriteFailsWithARetriedError ? "Simulated transient failure: deadlock detected" : "Simulated lasting failure of the failure record's write.");
            };
            using var logCapture = new DIGStopLogCapture("*");

            var exception = await Record.ExceptionAsync(() => harness.ProcessBatchAsync(1).WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken));

            Assert.IsAssignableFrom<OperationCanceledException>(exception);
            Assert.Equal([1L], harness.Writes);
            Assert.Empty(harness.Deletes);
            var record = harness.Records[0];
            Assert.Contains(logCapture.Events, logEvent => logEvent.StartsWith("Warn|", StringComparison.Ordinal) && logEvent.Contains("could not be removed before the adapter stopped", StringComparison.Ordinal)
                && logEvent.Contains($"id {record.id}", StringComparison.Ordinal) && logEvent.Contains(record.DVIRLogId.ToString(), StringComparison.Ordinal) && logEvent.Contains(record.DVIRDefectId.ToString(), StringComparison.Ordinal)
                && logEvent.Contains(DeleteFailureReason, StringComparison.Ordinal));
            Assert.DoesNotContain(logCapture.Events, logEvent => logEvent.StartsWith("Warn|", StringComparison.Ordinal) && logEvent.Contains(RecordedAsFailedWarning, StringComparison.Ordinal));
            Assert.DoesNotContain(logCapture.Events, logEvent => logEvent.Contains("neither removed nor recorded", StringComparison.Ordinal));
            Assert.DoesNotContain(logCapture.Events, logEvent => logEvent.StartsWith("Fatal|", StringComparison.Ordinal));
        }

        /// <summary>
        /// An update fails before anything is written to MyGeotab, without a stop: MyGeotab rejects the write, or the update
        /// fails validation (it holds neither a remark nor a repair status). The update is recorded as failed and its record
        /// removed, nothing is thrown, and neither the log nor the failure message says that it was applied in MyGeotab.
        /// Only a failure after MyGeotab accepted the update may say so.
        /// </summary>
        [Theory(Timeout = 30000)]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AFailureBeforeTheMyGeotabWrite_RecordsAFailure_RemovesTheRecord_AndDoesNotSayItWasApplied(bool myGeotabRejectsTheWrite)
        {
            var harness = new DVIRLogManipulator2Harness();
            if (myGeotabRejectsTheWrite)
            {
                harness.OnSet = () => throw new InvalidOperationException("Simulated MyGeotab failure.");
            }
            using var logCapture = new DIGStopLogCapture("*");

            var exception = await Record.ExceptionAsync(() => harness.ProcessBatchAsync(1, withData: myGeotabRejectsTheWrite).WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken));

            Assert.Null(exception);
            Assert.Empty(harness.Writes);
            Assert.Equal([1L], harness.Deletes);
            Assert.Single(harness.Failures);
            Assert.DoesNotContain(AppliedInMyGeotab, Assert.Single(harness.FailureReasons), StringComparison.Ordinal);
            Assert.DoesNotContain(logCapture.Events, logEvent => logEvent.Contains(AppliedInMyGeotab, StringComparison.Ordinal));
        }

        /// <summary>
        /// With the real MyGeotab API helper, over a simulated MyGeotab server that finds the update's DVIR log and then
        /// keeps timing out on its write: the adapter's stop, during the 10-second wait before the write's third attempt, ends
        /// the batch at once as a stop. The update's record stays queued, nothing is recorded as failed or logged as an error,
        /// and no further write is sent. Before, the helper's wait ignored the stop and its retries went on.
        /// </summary>
        [Fact(Timeout = 60000)]
        public async Task WithTheRealMyGeotabAPIHelper_AStopWhileTheWriteWaitsToRetry_EndsAsAStopAtOnce_AndKeepsTheUpdateQueued()
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var server = new FakeMyGeotabServer();
            var harness = new DVIRLogManipulator2Harness(myGeotabAPIHelper: server.CreateHelper());
            harness.AddRecords(1);
            var record = harness.Records[0];
            server
                .Reply("Get", FakeMyGeotabServer.Result("[{\"id\":\"" + Id.Create(record.DVIRLogId) + "\",\"dVIRDefects\":[{\"id\":\"" + Id.Create(record.DVIRDefectId) + "\"}]}]"))
                .Reply("Set", ServerTimeout);
            using var logCapture = new DIGStopLogCapture("*");

            var batch = harness.ReprocessBatchAsync();
            await MyGeotabRetryWaitStopTests.WaitForRequestCountAsync(server, "Set", 2, TimeSpan.FromSeconds(20), cancellationToken);
            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
            Assert.False(batch.IsCompleted, $"The batch ended before the stop, instead of retrying the write: {batch.Exception?.GetBaseException().Message}");
            var eventsBeforeTheStop = logCapture.Events.Count;

            harness.AdapterStopTokens.SignalStop();

            var exception = await Record.ExceptionAsync(() => batch.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken));
            Assert.False(exception is TimeoutException, "The batch was still running 2 seconds after the adapter's stop: the write's wait before its retry went on.");
            Assert.IsAssignableFrom<OperationCanceledException>(exception);
            Assert.Empty(harness.Failures);
            Assert.Empty(harness.Deletes);
            Assert.Equal(2, server.RequestCountFor("Set"));
            Assert.Empty(harness.FailureReasons);
            ApiServiceStopTests.AssertNoErrorLogged(logCapture.Events.Skip(eventsBeforeTheStop));
            // MyGeotab may have applied an attempt that timed out: a warning names the update, which is written again on the next run.
            Assert.Single(logCapture.Events, logEvent => logEvent.Contains(UnconfirmedWriteWarning, StringComparison.Ordinal) && logEvent.Contains($"id {record.id} ", StringComparison.Ordinal));
        }

        /// <summary>
        /// With the real MyGeotab API helper, over a simulated MyGeotab server that keeps timing out on the read of the update's
        /// DVIR log: the adapter's stop, during the 10-second wait before the read's third attempt, ends the batch at once as a
        /// stop, with the update's record queued, nothing recorded as failed or logged as an error, and no write sent.
        /// </summary>
        [Fact(Timeout = 60000)]
        public async Task WithTheRealMyGeotabAPIHelper_AStopWhileTheReadWaitsToRetry_EndsAsAStopAtOnce_AndKeepsTheUpdateQueued()
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var server = new FakeMyGeotabServer().Reply("Get", ServerTimeout).Reply("Set", FakeMyGeotabServer.Result("null"));
            var harness = new DVIRLogManipulator2Harness(myGeotabAPIHelper: server.CreateHelper());
            harness.AddRecords(1);
            using var logCapture = new DIGStopLogCapture("*");

            var batch = harness.ReprocessBatchAsync();
            await MyGeotabRetryWaitStopTests.WaitForRequestCountAsync(server, "Get", 2, TimeSpan.FromSeconds(20), cancellationToken);
            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
            Assert.False(batch.IsCompleted, $"The batch ended before the stop, instead of retrying the read: {batch.Exception?.GetBaseException().Message}");
            var eventsBeforeTheStop = logCapture.Events.Count;

            harness.AdapterStopTokens.SignalStop();

            var exception = await Record.ExceptionAsync(() => batch.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken));
            Assert.False(exception is TimeoutException, "The batch was still running 2 seconds after the adapter's stop: the read's wait before its retry went on.");
            Assert.IsAssignableFrom<OperationCanceledException>(exception);
            Assert.Empty(harness.Failures);
            Assert.Empty(harness.Deletes);
            Assert.Equal(2, server.RequestCountFor("Get"));
            Assert.Equal(0, server.RequestCountFor("Set"));
            Assert.Empty(harness.FailureReasons);
            ApiServiceStopTests.AssertNoErrorLogged(logCapture.Events.Skip(eventsBeforeTheStop));
            // No write was sent, so no warning says one may have been applied.
            Assert.DoesNotContain(logCapture.Events, logEvent => logEvent.Contains(UnconfirmedWriteWarning, StringComparison.Ordinal));
        }

        /// <summary>
        /// MyGeotab applies an update, and the delete of its record then fails with the failure that ends an execution of the
        /// transaction policy that stopped retrying: after its timeout retries, or after its consecutive lost connection retries
        /// (<see cref="DatabaseResilienceHelper.IsFailureAfterRetriesExhausted"/>). The update is not recorded as failed: the
        /// failure escapes, so that the service stops, the record stays queued, and an error names the update, its DVIRLog and its
        /// DVIRDefect, saying that the DVIRLog may already have been updated in MyGeotab.
        /// </summary>
        [Theory(Timeout = 30000)]
        [InlineData(DatabaseResilienceHelper.TimeoutRetriesExhaustedDataKey)]
        [InlineData(DatabaseResilienceHelper.LostConnectionRetriesExhaustedDataKey)]
        public async Task ADeleteThatFailsAfterTheTransactionPolicyStoppedRetrying_AfterTheMyGeotabWrite_StopsTheService_KeepsTheRecord_AndNamesTheUpdate(string retriesExhaustedDataKey)
        {
            var harness = new DVIRLogManipulator2Harness();
            harness.OnDelete = _ =>
            {
                var failure = new InvalidOperationException("Simulated failure after the transaction policy stopped retrying.");
                failure.Data[retriesExhaustedDataKey] = true;
                throw failure;
            };
            using var logCapture = new DIGStopLogCapture("*");

            var exception = await Record.ExceptionAsync(() => harness.ProcessBatchAsync(1).WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken));

            var failure = Assert.IsType<InvalidOperationException>(exception);
            Assert.True(DatabaseResilienceHelper.IsFailureAfterRetriesExhausted(failure));
            Assert.Equal([1L], harness.Writes);
            Assert.Empty(harness.Deletes);
            Assert.Empty(harness.Failures);
            var record = harness.Records[0];
            Assert.Contains(logCapture.Events, logEvent => logEvent.StartsWith("Error|", StringComparison.Ordinal) && logEvent.Contains("may already have been updated in MyGeotab", StringComparison.Ordinal)
                && logEvent.Contains($"id {record.id}", StringComparison.Ordinal) && logEvent.Contains(record.DVIRLogId.ToString(), StringComparison.Ordinal) && logEvent.Contains(record.DVIRDefectId.ToString(), StringComparison.Ordinal));
        }

        // Words of the warning logged when a stop ends a write that MyGeotab hasn't confirmed.
        const string UnconfirmedWriteWarning = "to MyGeotab, before MyGeotab confirmed it";

        // A timeout reported by the MyGeotab server: the helper retries it on the staggered schedule, 1 second before the first
        // retry and 10 seconds before the second.
        static readonly string ServerTimeout = FakeMyGeotabServer.Error("TimeoutException", "Operation timed out on the server.");
    }
}
