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
using MyGeotabAPIAdapter.GeotabObjectMappers;
using MyGeotabAPIAdapter.Logging;
using MyGeotabAPIAdapter.MyGeotabAPI;
using MyGeotabAPIAdapter.Services;
using Npgsql;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Runs one iteration of <see cref="LogRecordProcessor2"/> on stand-ins: the feed version that a batch with no rows to
    /// write saves, and the batch manifest's call site for an insert-only feed. And, over several iterations, the rollback
    /// after a batch that was fetched but not written.
    /// </summary>
    public class LogRecordProcessor2Tests
    {
        const long FeedVersionReached = 42;
        const long FeedVersionSavedBefore = 41;
        static readonly DateTime FirstCreated = new DateTime(2026, 10, 13, 12, 0, 0, DateTimeKind.Utc).AddTicks(1_234_567);
        static readonly DateTime LastCreated = FirstCreated.AddSeconds(1).AddTicks(1_111_104);

        static LogRecord BuildLogRecord(string id, DateTime? dateTime = null) => new() { Id = Id.Create(id), DateTime = dateTime ?? FirstCreated };

        // A duplicate key as Npgsql reports it from the bulk insert. The transaction retry policy doesn't retry it, so these
        // tests aren't slowed by its waits; SQL Server's error is retried first, which the opt-in database tests cover.
        static PostgresException UniqueViolation(string constraintName) => new($"duplicate key value violates unique constraint \"{constraintName}\"", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation, constraintName: constraintName);

        // A lost connection as SqlClient reports it, which the transaction retry policy retries.
        static Exception TransportLevelError() => new("A transport-level error has occurred when receiving results from the server. (provider: TCP Provider, error: 0 - An existing connection was forcibly closed by the remote host.)");

        /// <summary>
        /// A batch whose records are all filtered out writes no rows, but its tracking update must still save the feed
        /// version the batch reached. Otherwise a later rollback (after a lost connection, say) fetches again every such
        /// batch since the last one that wrote rows.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_ABatchWithNoRowsToWrite_SavesTheFeedVersionItReached()
        {
            var harness = new Harness(enableBatchManifest: false, keepRecords: false);

            await harness.RunOneIterationAsync(TestContext.Current.CancellationToken);

            Assert.Equal(new long?[] { FeedVersionReached }, harness.SavedFeedVersions);
        }

        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_ABatchWithRowsToWrite_SavesTheFeedVersionItReached()
        {
            var harness = new Harness(enableBatchManifest: false, keepRecords: true);

            await harness.RunOneIterationAsync(TestContext.Current.CancellationToken);

            Assert.Equal(new long?[] { FeedVersionReached }, harness.SavedFeedVersions);
        }

        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_BatchManifestSwitchedOff_RecordsNothing()
        {
            var harness = new Harness(enableBatchManifest: false, keepRecords: true);

            await harness.RunOneIterationAsync(TestContext.Current.CancellationToken);

            Assert.Equal(new[] { "rows", "tracking", "base.Commit" }, harness.Calls);
            harness.Recorder.VerifyNoOtherCalls();
        }

        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_BatchManifestSwitchedOn_ABatchWithNoRowsToWrite_RecordsNothing()
        {
            var harness = new Harness(enableBatchManifest: true, keepRecords: false);

            await harness.RunOneIterationAsync(TestContext.Current.CancellationToken);

            harness.Recorder.VerifyNoOtherCalls();
        }

        /// <summary>
        /// The batch's entry is written in the batch's own unit of work, after its rows and its tracking update and before
        /// the commit, so that it commits exactly when they do.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_BatchManifestSwitchedOn_RecordsTheBatchAfterItsRowsAndTrackingAndBeforeItsCommit()
        {
            var harness = new Harness(enableBatchManifest: true, keepRecords: true);
            harness.AcceptManifestEntries();

            await harness.RunOneIterationAsync(TestContext.Current.CancellationToken);

            Assert.Equal(new[] { "rows", "tracking", "manifest", "base.Commit" }, harness.Calls);
            var stream = GcapStreamCatalog.GetByTableName("LogRecords2");
            var expected = GcapManifestEntry.ForInsertOnlyFeed(stream, FeedVersionReached, harness.Rows.Count, FirstCreated, LastCreated,
                GcapLocatorChooser.ChooseForDeviceFeed(stream, harness.Rows.ConvertAll(row => (row.DeviceId, row.DateTime))));
            var entry = Assert.Single(harness.RecordedEntries);
            Assert.Same(stream, entry.Stream);
            Assert.Equal(FeedVersionReached, entry.FeedVersion);
            Assert.Equal(2, entry.RecordCount);
            Assert.True(entry.StampMin <= FirstCreated && entry.StampMax >= LastCreated, $"The stamps {entry.StampMin:O}..{entry.StampMax:O} must cover the rows'.");
            Assert.Equal(expected.StampMin, entry.StampMin);
            Assert.Equal(expected.StampMax, entry.StampMax);
            Assert.Equal(expected.KeyMin, entry.KeyMin);
            Assert.Equal(expected.KeyMax, entry.KeyMax);
            Assert.Equal(expected.Locator.Kind, entry.Locator.Kind);
            Assert.Equal(expected.LocatorBytes, entry.LocatorBytes);
        }

        /// <summary>
        /// A stop that lands inside the merge's action, with the batch manifest switched on: once the adapter stops, the
        /// tracking update's cache read ends with an <see cref="OperationCanceledException"/>. That is the adapter stopping,
        /// not a failure: the service must end cancelled, raising only the cancellation, with nothing logged at error or fatal
        /// and nothing handed to the state machine, and with the batch neither committed nor recorded in the manifest. Without
        /// the stop filter on the action's catch, the cancellation was logged at error on its way out.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_AStopInsideTheMergeWithTheBatchManifestSwitchedOn_EndsCanceled_WithNothingLoggedAtError()
        {
            var harness = new Harness(enableBatchManifest: true, keepRecords: true, stopTheAdapterAtTracking: true);
            harness.AcceptManifestEntries();

            var run = harness.StartExecuteAsync(TestContext.Current.CancellationToken);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            Assert.True(run.IsCanceled, $"The service ended {run.Status}, not Canceled.");
            Assert.Equal(new[] { "rows", "tracking" }, harness.Calls.Where(call => call is "rows" or "tracking" or "manifest" or "base.Commit"));
            Assert.Empty(harness.RecordedEntries);
            Assert.Empty(harness.StateMachine.HandledExceptions);
            var errors = harness.ExceptionHelper.Invocations
                .Where(invocation => invocation.Method.Name == nameof(IExceptionHelper.LogException) && invocation.Arguments[1] is NLogLogLevelName level && (level == NLogLogLevelName.Error || level == NLogLogLevelName.Fatal))
                .Select(invocation => $"{invocation.Arguments[1]}: {invocation.Arguments[0]}")
                .ToList();
            Assert.True(errors.Count == 0, "The stop was logged as a failure: " + string.Join(Environment.NewLine, errors));
        }

        /// <summary>
        /// A MyGeotab connection failure after a batch is fetched and before it is written (here, from the device filter's
        /// first-time initialisation) leaves the batch uncommitted. The next iteration must roll the feed back to the saved
        /// version before it fetches, so that the batch is fetched again and written. Without the rollback, once connectivity
        /// was reported restored before that iteration began, the feed went on from the failed batch's version and the batch
        /// was lost.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_AMyGeotabConnectionFailureBetweenTheFetchAndTheWrite_TheNextIterationRollsBackAndWritesTheBatch()
        {
            var failure = new MyGeotabConnectionException("MyGeotab could not be reached.");
            var harness = new FeedHarness(stopAtWait: 3, new FailingOnceDeviceFilterer(2, failure));
            harness.Feeder.Add(100, new LogRecord { Id = Id.Create("a1"), DateTime = FirstCreated });
            harness.Awaiter.OnWait = wait =>
            {
                if (wait == 1)
                {
                    harness.Feeder.Add(200, new LogRecord { Id = Id.Create("a2"), DateTime = FirstCreated });
                }
            };

            await harness.RunAsync(TestContext.Current.CancellationToken);

            Assert.Same(failure, Assert.Single(harness.StateMachine.HandledExceptions));
            Assert.Equal(new[] { NLogLogLevelName.Error }, harness.StateMachine.HandledLogLevels);
            Assert.Equal(new[] { "GetFeed", "GetFeed", "Rollback(100)", "GetFeed" }, harness.Feeder.Calls);
            Assert.Equal(new[] { "a1", "a2" }, harness.WrittenGeotabIds);
            Assert.Equal(new long?[] { 100, 200 }, harness.SavedFeedVersions);
        }

        /// <summary>
        /// MyGeotab sends a record again after it was stored: the write of its batch fails on the duplicate key. The record
        /// is skipped, keeping its stored row and metadata row as they are, and the rest of its batch is written, with its
        /// manifest entry and feed version. Before, the failure stopped the adapter, and the batch, fetched again after every
        /// restart, stopped it again.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_ARecordSentAgainAfterItWasStored_IsSkipped_AndTheRestOfItsBatchIsWritten()
        {
            using var log = new LogLineCapture(typeof(LogRecordProcessor2));
            var harness = new FeedHarness(stopAtWait: 3, new FixedDeviceFilterer(true), storedRowsModel: true, enableBatchManifest: true);
            harness.StateMachine.OnException = harness.Stop;
            harness.Feeder.Add(100, BuildLogRecord("a1"));
            harness.Awaiter.OnWait = wait =>
            {
                if (wait == 1)
                {
                    harness.Feeder.Add(200, BuildLogRecord("a1"), BuildLogRecord("a2"));
                }
            };

            await harness.RunAsync(TestContext.Current.CancellationToken);

            Assert.Empty(harness.StateMachine.HandledExceptions);
            Assert.Equal(new[] { "a1", "a2" }, harness.StoredGeotabIds);
            Assert.Same(harness.WrittenEntities.First(row => row.GeotabId == "a1"), harness.StoredRows[0]);
            Assert.Equal(new[] { harness.RowIdOf("a1"), harness.RowIdOf("a2") }, harness.StoredMetadataEntityIds);
            Assert.Equal(new (long?, int)[] { (100, 1), (200, 1) }, harness.ManifestEntries.Select(entry => (entry.FeedVersion, entry.RecordCount)));
            Assert.Equal(200L, harness.SavedFeedVersions.Last());
            Assert.Empty(harness.Feeder.Rollbacks);
            Assert.Equal(new[] { new[] { "a1", "a2" } }, harness.ReaderCallGeotabIds);
            Assert.Contains("INFO|The write of a batch of 2 LogRecord record(s) failed on a duplicate key. Checking which of them are already in the adapter database's LogRecords2 table, to write the others.", log.Lines);
            Assert.Contains("WARN|1 of 2 LogRecord records were already in the database and were skipped (MyGeotab sent them again); the others were written. Skipped: a1.", log.Lines);
        }

        /// <summary>
        /// The database applies a batch's commit but reports it as failed, and the transaction retry policy retries the write:
        /// the retry finds the batch's own rows. Every record is skipped, nothing is written again, and the batch's feed
        /// version is saved.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_ACommitAppliedButReportedFailed_IsNotWrittenAgain_AndItsFeedVersionIsSaved()
        {
            using var log = new LogLineCapture(typeof(LogRecordProcessor2));
            var harness = new FeedHarness(stopAtWait: 2, new FixedDeviceFilterer(true), storedRowsModel: true, enableBatchManifest: true);
            harness.StateMachine.OnException = harness.Stop;
            harness.Feeder.Add(100, BuildLogRecord("a1"), BuildLogRecord("a2"));
            harness.FailNextCommitAfterApplying(TransportLevelError());

            await harness.RunAsync(TestContext.Current.CancellationToken);

            Assert.Empty(harness.StateMachine.HandledExceptions);
            Assert.Equal(new[] { "a1", "a2" }, harness.StoredGeotabIds.Order());
            Assert.Equal(new (long?, int)[] { (100, 2) }, harness.ManifestEntries.Select(entry => (entry.FeedVersion, entry.RecordCount)));
            Assert.Equal(100L, harness.SavedFeedVersions.Last());
            Assert.Empty(harness.Feeder.Rollbacks);
            // The feed's batch holds its records in no set order.
            const string allSkipped = "WARN|All 2 LogRecord records in this batch were already in the database (MyGeotab sent them again, or an earlier attempt was committed although it was reported as failed) and were skipped. Skipped: ";
            Assert.Contains(log.Lines, line => line == allSkipped + "a1, a2." || line == allSkipped + "a2, a1.");
        }

        /// <summary>
        /// The recovery's own commit is applied but reported as failed, and the policy retries the recovery: its lookup, run
        /// again in the retried attempt, finds the record the recovery wrote, which is not written again.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_TheRecoverysOwnCommitAppliedButReportedFailed_IsNotWrittenAgain()
        {
            var harness = new FeedHarness(stopAtWait: 3, new FixedDeviceFilterer(true), storedRowsModel: true, enableBatchManifest: true);
            harness.StateMachine.OnException = harness.Stop;
            harness.Feeder.Add(100, BuildLogRecord("a1"));
            harness.Awaiter.OnWait = wait =>
            {
                if (wait == 1)
                {
                    harness.Feeder.Add(200, BuildLogRecord("a1"), BuildLogRecord("a2"));
                    harness.FailNextCommitAfterApplying(TransportLevelError());
                }
            };

            await harness.RunAsync(TestContext.Current.CancellationToken);

            Assert.Empty(harness.StateMachine.HandledExceptions);
            Assert.Equal(new[] { "a1", "a2" }, harness.StoredGeotabIds);
            Assert.Equal(new[] { "a1", "a2" }, harness.WrittenGeotabIds);
            Assert.Equal(new (long?, int)[] { (100, 1), (200, 1) }, harness.ManifestEntries.Select(entry => (entry.FeedVersion, entry.RecordCount)));
            Assert.Equal(2, harness.Model.ReaderCalls.Count);
        }

        /// <summary>
        /// The recovery's write fails on a duplicate key again: there is one recovery only, and its failure stops the adapter,
        /// as any failure of a write did before.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_ADuplicateKeyAgainAfterTheRecovery_IsFatal_AsBefore()
        {
            var harness = new FeedHarness(stopAtWait: 3, new FixedDeviceFilterer(true), storedRowsModel: true);
            harness.StateMachine.OnException = harness.Stop;
            harness.Model.ReaderReturnsNothing = true;
            harness.Feeder.Add(100, BuildLogRecord("a1"));
            harness.Awaiter.OnWait = wait =>
            {
                if (wait == 1)
                {
                    harness.Feeder.Add(200, BuildLogRecord("a1"), BuildLogRecord("a2"));
                }
            };

            await harness.RunAsync(TestContext.Current.CancellationToken);

            Assert.Equal(2, harness.DuplicateKeyErrorsRaised.Count);
            Assert.Same(harness.DuplicateKeyErrorsRaised[1], Assert.Single(harness.StateMachine.HandledExceptions));
            Assert.Equal(new[] { NLogLogLevelName.Fatal }, harness.StateMachine.HandledLogLevels);
            Assert.Single(harness.Model.ReaderCalls);
            Assert.Equal(new[] { "a1" }, harness.StoredGeotabIds);
            Assert.Empty(harness.Feeder.Rollbacks);
        }

        /// <summary>
        /// After a failed recovery, the batch isn't saved: with the state machine letting the service go on, the next
        /// iteration rolls back to the saved feed version, as it does after any failed write.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_AFailedRecovery_LeavesTheBatchUnsaved_SoTheNextIterationRollsBack()
        {
            var harness = new FeedHarness(stopAtWait: 3, new FixedDeviceFilterer(true), storedRowsModel: true);
            harness.Model.ReaderReturnsNothing = true;
            harness.Feeder.Add(100, BuildLogRecord("a1"));
            harness.Awaiter.OnWait = wait =>
            {
                if (wait == 1)
                {
                    harness.Feeder.Add(200, BuildLogRecord("a1"), BuildLogRecord("a2"));
                }
            };

            await harness.RunAsync(TestContext.Current.CancellationToken);

            Assert.Equal(new long?[] { 100 }, harness.Feeder.Rollbacks);
            Assert.All(harness.StateMachine.HandledLogLevels, level => Assert.Equal(NLogLogLevelName.Fatal, level));
            Assert.Equal(new[] { "a1" }, harness.StoredGeotabIds);
            Assert.Equal(new long?[] { 100 }, harness.SavedFeedVersions.Distinct());
        }

        /// <summary>
        /// A failure of a write that is not a duplicate key is handled as before, and nothing is looked up.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_AFailureThatIsNotADuplicateKey_IsUnchanged_AndNothingIsLookedUp()
        {
            var harness = new FeedHarness(stopAtWait: 2, new FixedDeviceFilterer(true), storedRowsModel: true);
            harness.StateMachine.OnException = harness.Stop;
            harness.Feeder.Add(100, BuildLogRecord("a1"));
            var failure = new InvalidOperationException("The write failed for a reason that no retry can fix.");
            harness.FailNextWrite(failure);

            await harness.RunAsync(TestContext.Current.CancellationToken);

            Assert.Same(failure, Assert.Single(harness.StateMachine.HandledExceptions));
            Assert.Equal(new[] { NLogLogLevelName.Fatal }, harness.StateMachine.HandledLogLevels);
            Assert.Empty(harness.Model.ReaderCalls);
        }

        /// <summary>
        /// Batches written without a duplicate key never look up stored records.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_TheNormalPath_NeverLooksUpStoredRecords()
        {
            var harness = new FeedHarness(stopAtWait: 3, new FixedDeviceFilterer(true), storedRowsModel: true, enableBatchManifest: true);
            harness.Feeder.Add(100, BuildLogRecord("a1"));
            harness.Awaiter.OnWait = wait =>
            {
                if (wait == 1)
                {
                    harness.Feeder.Add(200, BuildLogRecord("a2"));
                }
                else if (wait == 2)
                {
                    harness.Feeder.Add(300, BuildLogRecord("a3"));
                }
            };

            await harness.RunAsync(TestContext.Current.CancellationToken);

            Assert.Empty(harness.StateMachine.HandledExceptions);
            Assert.Equal(new[] { "a1", "a2", "a3" }, harness.StoredGeotabIds);
            Assert.Empty(harness.Model.ReaderCalls);
        }

        /// <summary>
        /// The manifest entry of a recovered batch counts only the rows written, and its stamps and keys are theirs.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_TheManifestEntryOfARecoveredBatch_CountsAndStampsOnlyTheRowsWritten()
        {
            var harness = new FeedHarness(stopAtWait: 2, new FixedDeviceFilterer(true), storedRowsModel: true, enableBatchManifest: true);
            harness.StateMachine.OnException = harness.Stop;
            harness.Feeder.Add(100, BuildLogRecord("a1"));
            harness.Awaiter.OnWait = wait =>
            {
                if (wait == 1)
                {
                    harness.Feeder.Add(200, BuildLogRecord("a1", FirstCreated.AddMinutes(-30)), BuildLogRecord("a2", FirstCreated.AddMinutes(1)), BuildLogRecord("a3", FirstCreated.AddMinutes(2)));
                }
            };

            await harness.RunAsync(TestContext.Current.CancellationToken);

            Assert.Empty(harness.StateMachine.HandledExceptions);
            var written = harness.StoredRows.Where(row => row.GeotabId is "a2" or "a3").ToList();
            var stream = GcapStreamCatalog.GetByTableName("LogRecords2");
            var expected = GcapManifestEntry.ForInsertOnlyFeed(stream, 200, 2, written.Min(row => row.RecordCreationTimeUtc), written.Max(row => row.RecordCreationTimeUtc),
                GcapLocatorChooser.ChooseForDeviceFeed(stream, written.ConvertAll(row => (row.DeviceId, row.DateTime))));
            var entry = harness.ManifestEntries.Single(manifestEntry => manifestEntry.FeedVersion == 200);
            Assert.Equal(2, entry.RecordCount);
            Assert.Equal(expected.StampMin, entry.StampMin);
            Assert.Equal(expected.StampMax, entry.StampMax);
            Assert.Equal(expected.KeyMin, entry.KeyMin);
            Assert.Equal(expected.KeyMax, entry.KeyMax);
            Assert.Equal(expected.LocatorBytes, entry.LocatorBytes);
        }

        /// <summary>
        /// A batch made only of records already stored writes nothing, and its unit of work still runs, which saves its feed
        /// version, without a manifest entry.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_ABatchOfRecordsAllAlreadyStored_WritesNothing_AndSavesItsFeedVersion()
        {
            var harness = new FeedHarness(stopAtWait: 2, new FixedDeviceFilterer(true), storedRowsModel: true, enableBatchManifest: true);
            harness.StateMachine.OnException = harness.Stop;
            harness.Feeder.Add(100, BuildLogRecord("a1"));
            harness.Awaiter.OnWait = wait =>
            {
                if (wait == 1)
                {
                    harness.Feeder.Add(200, BuildLogRecord("a1"));
                }
            };

            await harness.RunAsync(TestContext.Current.CancellationToken);

            Assert.Empty(harness.StateMachine.HandledExceptions);
            Assert.Equal(new long?[] { 100, 200 }, harness.SavedFeedVersions);
            Assert.Equal(new (long?, int)[] { (100, 1) }, harness.ManifestEntries.Select(entry => (entry.FeedVersion, entry.RecordCount)));
            Assert.Equal(new[] { "a1" }, harness.StoredGeotabIds);
            Assert.Equal(new[] { harness.RowIdOf("a1") }, harness.StoredMetadataEntityIds);
        }

        /// <summary>
        /// Another machine's name in the service's own tracking row: another copy of the adapter runs this service against the
        /// same database, so the start-up check must refuse to start it, before its start-up tracking write claims the row.
        /// The check must read the row the service writes (<see cref="AdapterService.LogRecordProcessor2"/>): a row that
        /// nothing writes holds no machine name, and a check of it passes whatever the service's own row holds.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task StartAsync_TheServicesOwnTrackingRowHoldsAnotherMachineName_FailsTheStartUpCheck_AndWritesNoTracking()
        {
            var harness = new StartUpHarness(ownRowMachineName: $"{Environment.MachineName}-ANOTHER", ownRowVersion: StartUpHarness.ThisAdapterVersion.ToString());

            var exception = await Assert.ThrowsAsync<Exception>(() => harness.Processor.StartAsync(TestContext.Current.CancellationToken));

            Assert.Contains($"'{nameof(AdapterService.LogRecordProcessor2)}'", exception.Message);
            harness.VerifyStartUpTrackingWrite(Times.Never());
        }

        /// <summary>
        /// A higher adapter version in the service's own tracking row: a newer copy of the adapter has run this service against
        /// the same database, so the start-up check must refuse to start this older one, before its start-up tracking write.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task StartAsync_TheServicesOwnTrackingRowHoldsAHigherVersion_FailsTheStartUpCheck_AndWritesNoTracking()
        {
            var higherVersion = new Version(StartUpHarness.ThisAdapterVersion.Major + 1, 0, 0, 0);
            var harness = new StartUpHarness(ownRowMachineName: Environment.MachineName, ownRowVersion: higherVersion.ToString());

            var exception = await Assert.ThrowsAsync<Exception>(() => harness.Processor.StartAsync(TestContext.Current.CancellationToken));

            Assert.Contains($"'{nameof(AdapterService.LogRecordProcessor2)}'", exception.Message);
            harness.VerifyStartUpTrackingWrite(Times.Never());
        }

        /// <summary>
        /// This machine's name and this adapter's version in the service's own tracking row, as its last start wrote them: the
        /// start-up check passes, and the start-up tracking write runs once, with this machine's name and this version.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task StartAsync_TheServicesOwnTrackingRowHoldsThisMachineAndVersion_PassesTheStartUpCheck_AndWritesItsTracking()
        {
            var harness = new StartUpHarness(ownRowMachineName: Environment.MachineName, ownRowVersion: StartUpHarness.ThisAdapterVersion.ToString());

            await harness.Processor.StartAsync(TestContext.Current.CancellationToken);

            harness.VerifyStartUpTrackingWrite(Times.Once(), harness.AdapterEnvironment.AdapterVersion.ToString(), harness.AdapterEnvironment.AdapterMachineName);
        }

        /// <summary>
        /// With machine name validation switched off (for a copy of the adapter moved to another machine, say), another
        /// machine's name in the service's own tracking row doesn't stop the service from starting.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task StartAsync_MachineNameValidationDisabled_AnotherMachineNameInTheServicesOwnRow_PassesTheStartUpCheck()
        {
            var harness = new StartUpHarness(ownRowMachineName: $"{Environment.MachineName}-ANOTHER", ownRowVersion: StartUpHarness.ThisAdapterVersion.ToString(), disableMachineNameValidation: true);

            await harness.Processor.StartAsync(TestContext.Current.CancellationToken);

            harness.VerifyStartUpTrackingWrite(Times.Once(), harness.AdapterEnvironment.AdapterVersion.ToString(), harness.AdapterEnvironment.AdapterMachineName);
        }

        /// <summary>
        /// A <see cref="LogRecordProcessor2"/> for tests of its start-up check, over a real <see cref="AdapterEnvironment{T}"/>
        /// and <see cref="AdapterEnvironmentValidator{T}"/> (this machine's name and the adapter's version), and a tracker whose
        /// list holds a never-written row for every <see cref="AdapterService"/> except the service's own, which holds the
        /// given machine name and version. The feed and the batch manifest are switched off, so that
        /// <see cref="LogRecordProcessor2.StartAsync"/> runs the check and the start-up tracking write and starts no loop.
        /// </summary>
        sealed class StartUpHarness
        {
            /// <summary>
            /// The adapter's version, as a real <see cref="AdapterEnvironment{T}"/> reports it.
            /// </summary>
            public static Version ThisAdapterVersion => typeof(AdapterEnvironment<DbOServiceTracking2>).Assembly.GetName().Version;

            public StartUpHarness(string ownRowMachineName, string ownRowVersion, bool disableMachineNameValidation = false)
            {
                var rows = Enum.GetValues<AdapterService>().Select(service => new DbOServiceTracking2 { ServiceId = service.ToString() }).ToList();
                var ownRow = rows.Single(row => row.ServiceId == nameof(AdapterService.LogRecordProcessor2));
                ownRow.AdapterMachineName = ownRowMachineName;
                ownRow.AdapterVersion = ownRowVersion;
                Tracker.Setup(serviceTracker => serviceTracker.GetDbOServiceTrackingListAsync()).ReturnsAsync(rows);

                var configuration = new Mock<IAdapterConfiguration>();
                configuration.Setup(adapterConfiguration => adapterConfiguration.DisableMachineNameValidation).Returns(disableMachineNameValidation);
                configuration.Setup(adapterConfiguration => adapterConfiguration.EnableLogRecordFeed).Returns(false);
                configuration.Setup(adapterConfiguration => adapterConfiguration.EnableBatchManifest).Returns(false);

                var context = new Mock<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>();
                context
                    .Setup(unitOfWorkContext => unitOfWorkContext.CreateUnitOfWork(Databases.AdapterDatabase))
                    .Returns(() => new UnitOfWork(new FakeDbConnection("adapter", new List<string>()), 30));

                Processor = new LogRecordProcessor2(configuration.Object, AdapterEnvironment, new NoWaitAwaiter<LogRecordProcessor2>(),
                    Mock.Of<IDbLogRecord2DbEntityMetadata2EntityMapper>(MockBehavior.Strict), Mock.Of<IExceptionHelper>(), Mock.Of<IGenericEntityPersister<DbEntityMetadata2>>(MockBehavior.Strict), Mock.Of<IGenericEntityPersister<DbLogRecord2>>(MockBehavior.Strict),
                    new FixedDeviceFilterer(true), new VersionedFeedFeeder<LogRecord>(), Mock.Of<IGeotabLogRecordDbLogRecord2ObjectMapper>(MockBehavior.Strict), new KeepAllSampler<LogRecord>(), Mock.Of<IMyGeotabAPIHelper>(), Tracker.Object,
                    new RecordingStateMachine(), context.Object, new Mock<IStoredFeedRecordIdReader>(MockBehavior.Strict).Object, Mock.Of<IGcapBatchManifestRecorder>(MockBehavior.Strict), Mock.Of<IGcapWriterStatusReporter>(MockBehavior.Strict), Mock.Of<IAdapterStopTokens>());
            }

            public AdapterEnvironment<DbOServiceTracking2> AdapterEnvironment { get; } = new(new AdapterEnvironmentValidator<DbOServiceTracking2>());
            public LogRecordProcessor2 Processor { get; }
            public Mock<IServiceTracker<DbOServiceTracking2>> Tracker { get; } = new();

            /// <summary>
            /// Verifies that the start-up tracking write of the service's own row (the version and machine name overload) ran
            /// <paramref name="times"/>, with <paramref name="adapterVersion"/> and <paramref name="adapterMachineName"/> if given.
            /// </summary>
            public void VerifyStartUpTrackingWrite(Times times, string adapterVersion = null, string adapterMachineName = null) => Tracker.Verify(serviceTracker =>
                serviceTracker.UpdateDbOServiceTrackingRecordAsync(It.IsAny<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>(), AdapterService.LogRecordProcessor2,
                    It.Is<string>(version => adapterVersion == null || version == adapterVersion), It.Is<string>(machineName => adapterMachineName == null || machineName == adapterMachineName)), times);
        }

        /// <summary>
        /// A <see cref="LogRecordProcessor2"/> over stand-ins, for tests that follow a feed over several iterations: a
        /// <see cref="VersionedFeedFeeder{T}"/>, the given device filterer, a rows persister that fails as told
        /// (<see cref="FailNextWrite"/>) and records each write otherwise, a recording metadata persister, a recording batch
        /// manifest (used with <c>enableBatchManifest</c>), and a tracking record that holds the last feed version saved. A
        /// record's row id is the same each time it is mapped, as the real mapper's is. Commits always succeed. An exception
        /// handed to the state machine doesn't end the run, which stops at the <c>stopAtWait</c>th wait between iterations.
        /// With <c>storedRowsModel</c>, the rows are written to a <see cref="StoredFeedRecordModel"/> as well, whose key
        /// rejects an id already stored and whose commits can fail after applying (<see cref="FailNextCommitAfterApplying"/>),
        /// and it is the processor's stored record reader; without it, a stored record lookup fails the iteration.
        /// </summary>
        sealed class FeedHarness
        {
            readonly CancellationTokenSource stopping = new();
            readonly LogRecordProcessor2 processor;
            readonly Queue<Exception> writeFailures = new();
            readonly Dictionary<string, long> rowIdsByGeotabId = new();
            readonly ModelTable<DbLogRecord2, long> rowsTable;
            readonly ModelTable<DbEntityMetadata2, long> metadataTable;
            long nextRowId = 1;

            public FeedHarness(int stopAtWait, IGeotabDeviceFilterer deviceFilterer, bool storedRowsModel = false, bool enableBatchManifest = false)
            {
                Awaiter = new CountingAwaiter<LogRecordProcessor2>(stopping, stopAtWait);
                if (storedRowsModel)
                {
                    Model = new StoredFeedRecordModel();
                    rowsTable = Model.AddTable<DbLogRecord2, long>(row => row.id, () => RaiseDuplicateKey("PK_LogRecords2"), StoredFeedRecordTable.LogRecords2);
                    metadataTable = Model.AddTable<DbEntityMetadata2, long>(metadata => metadata.EntityId, null);
                }

                var configuration = new Mock<IAdapterConfiguration>();
                configuration.Setup(adapterConfiguration => adapterConfiguration.LogRecordFeedIntervalSeconds).Returns(30);
                configuration.Setup(adapterConfiguration => adapterConfiguration.EnableBatchManifest).Returns(enableBatchManifest);

                var rowsMapper = new Mock<IGeotabLogRecordDbLogRecord2ObjectMapper>();
                rowsMapper
                    .Setup(mapper => mapper.CreateEntities(It.IsAny<List<LogRecord>>()))
                    .Returns((List<LogRecord> records) => records.ConvertAll(record => new DbLogRecord2 { id = RowIdOf(record.Id.ToString()), GeotabId = record.Id.ToString(), DeviceId = 7, DateTime = record.DateTime.Value, RecordCreationTimeUtc = DateTime.UtcNow }));
                var metadataMapper = new Mock<IDbLogRecord2DbEntityMetadata2EntityMapper>();
                metadataMapper
                    .Setup(mapper => mapper.CreateEntities(It.IsAny<List<DbLogRecord2>>()))
                    .Returns((List<DbLogRecord2> rows) => rows.ConvertAll(row => new DbEntityMetadata2 { EntityId = row.id, DateTime = row.DateTime, DeviceId = row.DeviceId }));

                var rowsPersister = new Mock<IGenericEntityPersister<DbLogRecord2>>();
                rowsPersister
                    .Setup(persister => persister.PersistEntitiesToDatabaseAsync(It.IsAny<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>(),
                        It.IsAny<IEnumerable<DbLogRecord2>>(), It.IsAny<CancellationTokenSource>(), It.IsAny<Logging.LogLevel>(), It.IsAny<bool>(), It.IsAny<bool>()))
                    .Returns((IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> _, IEnumerable<DbLogRecord2> entities,
                        CancellationTokenSource _, Logging.LogLevel _, bool _, bool _) =>
                    {
                        if (writeFailures.TryDequeue(out var failure))
                        {
                            throw failure;
                        }
                        rowsTable?.Write(entities);
                        WrittenEntities.AddRange(entities);
                        WrittenGeotabIds.AddRange(entities.Select(entity => entity.GeotabId));
                        return Task.CompletedTask;
                    });
                var metadataPersister = new Mock<IGenericEntityPersister<DbEntityMetadata2>>();
                metadataPersister
                    .Setup(persister => persister.PersistEntitiesToDatabaseAsync(It.IsAny<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>(),
                        It.IsAny<IEnumerable<DbEntityMetadata2>>(), It.IsAny<CancellationTokenSource>(), It.IsAny<Logging.LogLevel>(), It.IsAny<bool>(), It.IsAny<bool>()))
                    .Returns((IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> _, IEnumerable<DbEntityMetadata2> entities,
                        CancellationTokenSource _, Logging.LogLevel _, bool _, bool _) =>
                    {
                        metadataTable?.Write(entities);
                        return Task.CompletedTask;
                    });

                var recorder = new Mock<IGcapBatchManifestRecorder>(MockBehavior.Strict);
                recorder
                    .Setup(manifestRecorder => manifestRecorder.RecordInsertOnlyFeedBatchAsync(It.IsAny<IDatabaseUnitOfWorkContext>(), It.IsAny<GcapManifestEntry>(), It.IsAny<CancellationToken>()))
                    .Returns((IDatabaseUnitOfWorkContext _, GcapManifestEntry entry, CancellationToken _) =>
                    {
                        ManifestEntries.Add(entry);
                        return Task.CompletedTask;
                    });

                var tracker = new Mock<IServiceTracker<DbOServiceTracking2>>();
                tracker
                    .Setup(serviceTracker => serviceTracker.GetLogRecordService2InfoAsync())
                    .ReturnsAsync(() => new DbOServiceTracking2 { LastProcessedFeedVersion = SavedFeedVersions.LastOrDefault() });
                tracker
                    .Setup(serviceTracker => serviceTracker.UpdateDbOServiceTrackingRecordAsync(It.IsAny<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>(),
                        AdapterService.LogRecordProcessor2, It.IsAny<DateTime?>(), It.IsAny<long?>()))
                    .Returns((IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> _, AdapterService _, DateTime? _, long? lastProcessedFeedVersion) =>
                    {
                        SavedFeedVersions.Add(lastProcessedFeedVersion);
                        return Task.CompletedTask;
                    });

                var context = new Mock<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>();
                context
                    .Setup(unitOfWorkContext => unitOfWorkContext.CreateUnitOfWork(Databases.AdapterDatabase))
                    .Returns(() => Model?.CreateUnitOfWork() ?? new UnitOfWork(new FakeDbConnection("adapter", new List<string>()), 30));

                processor = new LogRecordProcessor2(configuration.Object, Mock.Of<IAdapterEnvironment<DbOServiceTracking2>>(), Awaiter,
                    metadataMapper.Object, Mock.Of<IExceptionHelper>(), metadataPersister.Object, rowsPersister.Object,
                    deviceFilterer, Feeder, rowsMapper.Object, new KeepAllSampler<LogRecord>(), Mock.Of<IMyGeotabAPIHelper>(), tracker.Object,
                    StateMachine, context.Object, (IStoredFeedRecordIdReader)Model ?? new NoRecoveryExpectedReader(), recorder.Object, Mock.Of<IGcapWriterStatusReporter>(MockBehavior.Strict), Mock.Of<IAdapterStopTokens>());
            }

            public CountingAwaiter<LogRecordProcessor2> Awaiter { get; }
            public VersionedFeedFeeder<LogRecord> Feeder { get; } = new() { AdapterServiceType = AdapterService.LogRecordProcessor2 };
            public List<GcapManifestEntry> ManifestEntries { get; } = new();
            public List<long?> SavedFeedVersions { get; } = new();
            public RecordingStateMachine StateMachine { get; } = new();
            public List<DbLogRecord2> WrittenEntities { get; } = new();
            public List<string> WrittenGeotabIds { get; } = new();

            /// <summary>
            /// The model of the tables, with <c>storedRowsModel</c>; otherwise <c>null</c>.
            /// </summary>
            public StoredFeedRecordModel Model { get; }

            /// <summary>
            /// The duplicate key errors the model raised, in order.
            /// </summary>
            public List<PostgresException> DuplicateKeyErrorsRaised { get; } = new();

            /// <summary>
            /// The rows the model has committed, in order.
            /// </summary>
            public IReadOnlyList<DbLogRecord2> StoredRows => rowsTable.Committed;

            public List<string> StoredGeotabIds => StoredRows.Select(row => row.GeotabId).ToList();

            public List<long> StoredMetadataEntityIds => metadataTable.Committed.Select(metadata => metadata.EntityId).ToList();

            /// <summary>
            /// The GeotabIds each stored record lookup asked for, sorted, one list per lookup.
            /// </summary>
            public string[][] ReaderCallGeotabIds => Model.ReaderCalls.Select(call => call.Select(id => rowIdsByGeotabId.Single(entry => entry.Value == (long)id).Key).Order().ToArray()).ToArray();

            /// <summary>
            /// The row id of the record with <paramref name="geotabId"/>: the same each time it is mapped.
            /// </summary>
            public long RowIdOf(string geotabId) => rowIdsByGeotabId.TryGetValue(geotabId, out var id) ? id : rowIdsByGeotabId[geotabId] = nextRowId++;

            /// <summary>
            /// Has the rows persister's next write fail with <paramref name="failure"/>, once.
            /// </summary>
            public void FailNextWrite(Exception failure) => writeFailures.Enqueue(failure);

            /// <summary>
            /// Has the model's next commit that runs apply its rows and then fail with <paramref name="failure"/>.
            /// </summary>
            public void FailNextCommitAfterApplying(Exception failure) => Model.FailNextCommitAfterApplying(failure);

            /// <summary>
            /// Ends the run, as the stopping token does.
            /// </summary>
            public void Stop() => stopping.Cancel();

            PostgresException RaiseDuplicateKey(string constraintName)
            {
                var duplicateKey = UniqueViolation(constraintName);
                DuplicateKeyErrorsRaised.Add(duplicateKey);
                return duplicateKey;
            }

            /// <summary>
            /// Runs the processor's loop directly, so that the test controls its stopping token.
            /// </summary>
            public Task RunAsync(CancellationToken testCancellationToken)
            {
                testCancellationToken.Register(stopping.Cancel);
                var executeAsync = typeof(BackgroundService).GetMethod("ExecuteAsync", BindingFlags.Instance | BindingFlags.NonPublic);
                return (Task)executeAsync.Invoke(processor, new object[] { stopping.Token });
            }
        }

        /// <summary>
        /// A <see cref="LogRecordProcessor2"/> over stand-ins whose feeder returns a batch of two records. The first tracking
        /// update ends the service's loop, so one iteration runs, or, with <c>stopTheAdapterAtTracking</c>, signals the
        /// adapter's stop and ends with the <see cref="OperationCanceledException"/> the tracker's cache read then raises.
        /// <see cref="Calls"/> records, in order, the rows' write, the tracking update, the manifest entry and the unit of
        /// work's commit.
        /// </summary>
        sealed class Harness
        {
            readonly CancellationTokenSource stopping = new();
            readonly RecordingStateMachine stateMachine = new();
            readonly LogRecordProcessor2 processor;
            UnitOfWork unitOfWork;

            public Harness(bool enableBatchManifest, bool keepRecords, bool stopTheAdapterAtTracking = false)
            {
                Rows = new List<DbLogRecord2>
                {
                    new() { id = 1, DeviceId = 7, DateTime = FirstCreated.AddMinutes(-5), RecordCreationTimeUtc = FirstCreated },
                    new() { id = 2, DeviceId = 7, DateTime = FirstCreated.AddMinutes(-4), RecordCreationTimeUtc = LastCreated },
                };

                var configuration = new Mock<IAdapterConfiguration>();
                configuration.Setup(adapterConfiguration => adapterConfiguration.EnableBatchManifest).Returns(enableBatchManifest);

                var feeder = new FixedBatchFeeder<LogRecord> { Batch = { new LogRecord(), new LogRecord() }, LastFeedVersion = FeedVersionReached };

                var rowsMapper = new Mock<IGeotabLogRecordDbLogRecord2ObjectMapper>();
                rowsMapper
                    .Setup(mapper => mapper.CreateEntities(It.IsAny<List<LogRecord>>()))
                    .Returns((List<LogRecord> records) => records.Count == 0 ? new List<DbLogRecord2>() : Rows.ToList());
                var metadataMapper = new Mock<IDbLogRecord2DbEntityMetadata2EntityMapper>();
                metadataMapper
                    .Setup(mapper => mapper.CreateEntities(It.IsAny<List<DbLogRecord2>>()))
                    .Returns(new List<DbEntityMetadata2>());

                // The rows' write starts the unit of work's transaction, as a real write does, so that its commit is recorded.
                var rowsPersister = new Mock<IGenericEntityPersister<DbLogRecord2>>();
                rowsPersister
                    .Setup(persister => persister.PersistEntitiesToDatabaseAsync(It.IsAny<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>(),
                        It.IsAny<IEnumerable<DbLogRecord2>>(), It.IsAny<CancellationTokenSource>(), It.IsAny<Logging.LogLevel>(), It.IsAny<bool>(), It.IsAny<bool>()))
                    .Returns((IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> _, IEnumerable<DbLogRecord2> entities,
                        CancellationTokenSource _, Logging.LogLevel _, bool _, bool _) =>
                    {
                        if (entities.Any())
                        {
                            Calls.Add("rows");
                            _ = unitOfWork.Transaction;
                        }
                        return Task.CompletedTask;
                    });

                var tracker = new Mock<IServiceTracker<DbOServiceTracking2>>();
                tracker
                    .Setup(serviceTracker => serviceTracker.GetLogRecordService2InfoAsync())
                    .ReturnsAsync(new DbOServiceTracking2 { LastProcessedFeedVersion = FeedVersionSavedBefore });
                tracker
                    .Setup(serviceTracker => serviceTracker.UpdateDbOServiceTrackingRecordAsync(It.IsAny<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>(),
                        AdapterService.LogRecordProcessor2, It.IsAny<DateTime?>(), It.IsAny<long?>()))
                    .Returns(async (IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> _, AdapterService _, DateTime? _, long? lastProcessedFeedVersion) =>
                    {
                        Calls.Add("tracking");
                        SavedFeedVersions.Add(lastProcessedFeedVersion);
                        if (stopTheAdapterAtTracking)
                        {
                            AdapterStopTokens.SignalStop();
                            throw new OperationCanceledException(AdapterStopTokens.Stopping);
                        }
                        await stopping.CancelAsync();
                    });

                var context = new Mock<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>();
                context
                    .Setup(unitOfWorkContext => unitOfWorkContext.CreateUnitOfWork(Databases.AdapterDatabase))
                    .Returns(() => unitOfWork = new UnitOfWork(new FakeDbConnection("base", Calls), 30));

                stateMachine.OnException = stopping.Cancel;
                processor = new LogRecordProcessor2(configuration.Object, Mock.Of<IAdapterEnvironment<DbOServiceTracking2>>(), new NoWaitAwaiter<LogRecordProcessor2>(),
                    metadataMapper.Object, ExceptionHelper.Object, Mock.Of<IGenericEntityPersister<DbEntityMetadata2>>(), rowsPersister.Object,
                    new FixedDeviceFilterer(keepRecords), feeder, rowsMapper.Object, new KeepAllSampler<LogRecord>(), Mock.Of<IMyGeotabAPIHelper>(), tracker.Object,
                    stateMachine, context.Object, new Mock<IStoredFeedRecordIdReader>(MockBehavior.Strict).Object, Recorder.Object, Mock.Of<IGcapWriterStatusReporter>(MockBehavior.Strict), AdapterStopTokens);
            }

            public SwappableAdapterStopTokens AdapterStopTokens { get; } = new();
            public List<string> Calls { get; } = new();
            public Mock<IExceptionHelper> ExceptionHelper { get; } = new();
            public List<GcapManifestEntry> RecordedEntries { get; } = new();
            public Mock<IGcapBatchManifestRecorder> Recorder { get; } = new(MockBehavior.Strict);
            public List<DbLogRecord2> Rows { get; }
            public List<long?> SavedFeedVersions { get; } = new();
            public RecordingStateMachine StateMachine => stateMachine;

            /// <summary>
            /// Lets the strict <see cref="Recorder"/> accept insert-only feed entries, recording each.
            /// </summary>
            public void AcceptManifestEntries()
            {
                Recorder
                    .Setup(recorder => recorder.RecordInsertOnlyFeedBatchAsync(It.IsAny<IDatabaseUnitOfWorkContext>(), It.IsAny<GcapManifestEntry>(), It.IsAny<CancellationToken>()))
                    .Returns((IDatabaseUnitOfWorkContext _, GcapManifestEntry entry, CancellationToken _) =>
                    {
                        Calls.Add("manifest");
                        RecordedEntries.Add(entry);
                        return Task.CompletedTask;
                    });
            }

            /// <summary>
            /// Runs the service until its first tracking update, or until <paramref name="testCancellationToken"/> is
            /// cancelled (the test's timeout).
            /// </summary>
            public async Task RunOneIterationAsync(CancellationToken testCancellationToken)
            {
                using var testCancellation = testCancellationToken.Register(stopping.Cancel);
                var executeAsync = typeof(BackgroundService).GetMethod("ExecuteAsync", BindingFlags.Instance | BindingFlags.NonPublic);
                await (Task)executeAsync.Invoke(processor, new object[] { stopping.Token });
                Assert.True(stateMachine.HandledExceptions.Count == 0, $"The iteration failed: {string.Join(Environment.NewLine, stateMachine.HandledExceptions)}");
            }

            /// <summary>
            /// Starts the service, which runs until it ends by itself or <paramref name="testCancellationToken"/> is cancelled
            /// (the test's timeout), and returns its task.
            /// </summary>
            public Task StartExecuteAsync(CancellationToken testCancellationToken)
            {
                testCancellationToken.Register(stopping.Cancel);
                var executeAsync = typeof(BackgroundService).GetMethod("ExecuteAsync", BindingFlags.Instance | BindingFlags.NonPublic);
                return (Task)executeAsync.Invoke(processor, new object[] { stopping.Token });
            }
        }
    }
}
