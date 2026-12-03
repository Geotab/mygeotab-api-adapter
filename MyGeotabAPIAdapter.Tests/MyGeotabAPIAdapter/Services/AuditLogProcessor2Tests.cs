using Geotab.Checkmate.ObjectModel;
using Microsoft.Extensions.Hosting;
using Moq;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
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
    /// Runs <see cref="AuditLogProcessor2"/> on stand-ins over several iterations of a simulated feed: what a duplicate key
    /// does to the write of a batch. A record sent again after it was stored is skipped, and the rest of its batch written.
    /// </summary>
    public class AuditLogProcessor2Tests
    {
        static readonly DateTime RecordTime = new(2026, 11, 9, 12, 0, 0, DateTimeKind.Utc);

        static Audit BuildAudit(string id, DateTime? dateTime = null) => new() { Id = Id.Create(id), Name = "test", Comment = id, UserName = "test@example.com", DateTime = dateTime ?? RecordTime };

        // A duplicate key as Npgsql reports it from the bulk insert. The transaction retry policy doesn't retry it, so these
        // tests aren't slowed by its waits; SQL Server's error is retried first, which the opt-in database tests cover.
        static PostgresException UniqueViolation(string constraintName) => new($"duplicate key value violates unique constraint \"{constraintName}\"", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation, constraintName: constraintName);

        // A lost connection as SqlClient reports it, which the transaction retry policy retries.
        static Exception TransportLevelError() => new("A transport-level error has occurred when receiving results from the server. (provider: TCP Provider, error: 0 - An existing connection was forcibly closed by the remote host.)");

        /// <summary>
        /// MyGeotab sends a record again after it was stored: the write of its batch fails on the duplicate key. The record
        /// is skipped, keeping its stored row as it is, and the rest of its batch is written, with its manifest entry and feed
        /// version. Before, the failure stopped the adapter, and the batch, fetched again after every restart, stopped it
        /// again.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_ARecordSentAgainAfterItWasStored_IsSkipped_AndTheRestOfItsBatchIsWritten()
        {
            using var log = new LogLineCapture(typeof(AuditLogProcessor2));
            var harness = new FeedHarness(stopAtWait: 3, enableBatchManifest: true);
            harness.Feeder.Add(100, BuildAudit("a1"));
            harness.Awaiter.OnWait = wait =>
            {
                if (wait == 1)
                {
                    harness.Feeder.Add(200, BuildAudit("a1"), BuildAudit("a2"));
                }
            };

            await harness.RunAsync(TestContext.Current.CancellationToken);

            Assert.Empty(harness.StateMachine.HandledExceptions);
            Assert.Equal(new[] { "a1", "a2" }, harness.StoredGeotabIds);
            Assert.Same(harness.WrittenEntities.First(row => row.GeotabId == "a1"), harness.StoredRows[0]);
            Assert.Equal(new (long?, int)[] { (100, 1), (200, 1) }, harness.ManifestEntries.Select(entry => (entry.FeedVersion, entry.RecordCount)));
            Assert.Equal(200L, harness.SavedFeedVersions.Last());
            Assert.Empty(harness.Feeder.Rollbacks);
            Assert.Equal(new[] { new[] { "a1", "a2" } }, harness.ReaderCallGeotabIds);
            Assert.Contains("INFO|The write of a batch of 2 Audit record(s) failed on a duplicate key. Checking which of them are already in the adapter database's AuditLogs2 table, to write the others.", log.Lines);
            Assert.Contains("WARN|1 of 2 Audit records were already in the database and were skipped (MyGeotab sent them again); the others were written. Skipped: a1.", log.Lines);
        }

        /// <summary>
        /// The database applies a batch's commit but reports it as failed, and the transaction retry policy retries the write:
        /// the retry finds the batch's own rows. Every record is skipped, nothing is written again, and the batch's feed
        /// version is saved.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_ACommitAppliedButReportedFailed_IsNotWrittenAgain_AndItsFeedVersionIsSaved()
        {
            using var log = new LogLineCapture(typeof(AuditLogProcessor2));
            var harness = new FeedHarness(stopAtWait: 2, enableBatchManifest: true);
            harness.Feeder.Add(100, BuildAudit("a1"), BuildAudit("a2"));
            harness.Model.FailNextCommitAfterApplying(TransportLevelError());

            await harness.RunAsync(TestContext.Current.CancellationToken);

            Assert.Empty(harness.StateMachine.HandledExceptions);
            Assert.Equal(new[] { "a1", "a2" }, harness.StoredGeotabIds.Order());
            Assert.Equal(new (long?, int)[] { (100, 2) }, harness.ManifestEntries.Select(entry => (entry.FeedVersion, entry.RecordCount)));
            Assert.Equal(100L, harness.SavedFeedVersions.Last());
            Assert.Empty(harness.Feeder.Rollbacks);
            // The feed's batch holds its records in no set order.
            const string allSkipped = "WARN|All 2 Audit records in this batch were already in the database (MyGeotab sent them again, or an earlier attempt was committed although it was reported as failed) and were skipped. Skipped: ";
            Assert.Contains(log.Lines, line => line == allSkipped + "a1, a2." || line == allSkipped + "a2, a1.");
        }

        /// <summary>
        /// The recovery's own commit is applied but reported as failed, and the policy retries the recovery: its lookup, run
        /// again in the retried attempt, finds the record the recovery wrote, which is not written again.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_TheRecoverysOwnCommitAppliedButReportedFailed_IsNotWrittenAgain()
        {
            var harness = new FeedHarness(stopAtWait: 3, enableBatchManifest: true);
            harness.Feeder.Add(100, BuildAudit("a1"));
            harness.Awaiter.OnWait = wait =>
            {
                if (wait == 1)
                {
                    harness.Feeder.Add(200, BuildAudit("a1"), BuildAudit("a2"));
                    harness.Model.FailNextCommitAfterApplying(TransportLevelError());
                }
            };

            await harness.RunAsync(TestContext.Current.CancellationToken);

            Assert.Empty(harness.StateMachine.HandledExceptions);
            Assert.Equal(new[] { "a1", "a2" }, harness.StoredGeotabIds);
            Assert.Equal(new[] { "a1", "a2" }, harness.WrittenEntities.Select(row => row.GeotabId));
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
            var harness = new FeedHarness(stopAtWait: 3);
            harness.Model.ReaderReturnsNothing = true;
            harness.Feeder.Add(100, BuildAudit("a1"));
            harness.Awaiter.OnWait = wait =>
            {
                if (wait == 1)
                {
                    harness.Feeder.Add(200, BuildAudit("a1"), BuildAudit("a2"));
                }
            };

            await harness.RunAsync(TestContext.Current.CancellationToken);

            Assert.Equal(2, harness.DuplicateKeyErrorsRaised.Count);
            Assert.Same(harness.DuplicateKeyErrorsRaised[1], Assert.Single(harness.StateMachine.HandledExceptions));
            Assert.Equal(new[] { NLogLogLevelName.Fatal }, harness.StateMachine.HandledLogLevels);
            Assert.Single(harness.Model.ReaderCalls);
            Assert.Equal(new[] { "a1" }, harness.StoredGeotabIds);
        }

        /// <summary>
        /// After a failed recovery, the batch isn't saved: with the state machine letting the service go on, the next
        /// iteration rolls back to the saved feed version, as it does after any failed write.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_AFailedRecovery_LeavesTheBatchUnsaved_SoTheNextIterationRollsBack()
        {
            var harness = new FeedHarness(stopAtWait: 3);
            harness.StateMachine.OnException = () => { };
            harness.Model.ReaderReturnsNothing = true;
            harness.Feeder.Add(100, BuildAudit("a1"));
            harness.Awaiter.OnWait = wait =>
            {
                if (wait == 1)
                {
                    harness.Feeder.Add(200, BuildAudit("a1"), BuildAudit("a2"));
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
            var harness = new FeedHarness(stopAtWait: 2);
            harness.Feeder.Add(100, BuildAudit("a1"));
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
            var harness = new FeedHarness(stopAtWait: 3, enableBatchManifest: true);
            harness.Feeder.Add(100, BuildAudit("a1"));
            harness.Awaiter.OnWait = wait =>
            {
                if (wait == 1)
                {
                    harness.Feeder.Add(200, BuildAudit("a2"));
                }
                else if (wait == 2)
                {
                    harness.Feeder.Add(300, BuildAudit("a3"));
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
            var harness = new FeedHarness(stopAtWait: 2, enableBatchManifest: true);
            harness.Feeder.Add(100, BuildAudit("a1"));
            harness.Awaiter.OnWait = wait =>
            {
                if (wait == 1)
                {
                    harness.Feeder.Add(200, BuildAudit("a1", RecordTime.AddMinutes(-30)), BuildAudit("a2", RecordTime.AddMinutes(1)), BuildAudit("a3", RecordTime.AddMinutes(2)));
                }
            };

            await harness.RunAsync(TestContext.Current.CancellationToken);

            Assert.Empty(harness.StateMachine.HandledExceptions);
            var written = harness.StoredRows.Where(row => row.GeotabId is "a2" or "a3").ToList();
            var stream = GcapStreamCatalog.GetByTableName("AuditLogs2");
            var expected = GcapManifestEntry.ForInsertOnlyFeed(stream, 200, 2, written.Min(row => row.RecordCreationTimeUtc), written.Max(row => row.RecordCreationTimeUtc),
                GcapLocatorChooser.ChooseForKeyList(stream, written.ConvertAll(row => (row.id, row.DateTime))));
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
            var harness = new FeedHarness(stopAtWait: 2, enableBatchManifest: true);
            harness.Feeder.Add(100, BuildAudit("a1"));
            harness.Awaiter.OnWait = wait =>
            {
                if (wait == 1)
                {
                    harness.Feeder.Add(200, BuildAudit("a1"));
                }
            };

            await harness.RunAsync(TestContext.Current.CancellationToken);

            Assert.Empty(harness.StateMachine.HandledExceptions);
            Assert.Equal(new long?[] { 100, 200 }, harness.SavedFeedVersions);
            Assert.Equal(new (long?, int)[] { (100, 1) }, harness.ManifestEntries.Select(entry => (entry.FeedVersion, entry.RecordCount)));
            Assert.Equal(new[] { "a1" }, harness.StoredGeotabIds);
        }

        /// <summary>
        /// An <see cref="AuditLogProcessor2"/> over stand-ins, for tests that follow a feed over several iterations: a
        /// <see cref="VersionedFeedFeeder{T}"/>, a rows mapper that gives a record the same id each time it is mapped, as the
        /// real mapper does, a rows persister that fails as told (<see cref="FailNextWrite"/>) and otherwise writes to a
        /// <see cref="StoredFeedRecordModel"/>, whose key rejects an id already stored, and records each write, a recording
        /// batch manifest (used with <c>enableBatchManifest</c>), and a tracking record that holds the last feed version saved.
        /// The model is the processor's stored record reader. The first exception handed to the state machine ends the run
        /// (unless the test replaces <see cref="RecordingStateMachine.OnException"/>), which otherwise stops at the
        /// <c>stopAtWait</c>th wait between iterations.
        /// </summary>
        sealed class FeedHarness
        {
            readonly CancellationTokenSource stopping = new();
            readonly AuditLogProcessor2 processor;
            readonly Queue<Exception> writeFailures = new();
            readonly Dictionary<string, Guid> rowIdsByGeotabId = new();
            readonly ModelTable<DbAuditLog2, Guid> rowsTable;

            public FeedHarness(int stopAtWait, bool enableBatchManifest = false)
            {
                Awaiter = new CountingAwaiter<AuditLogProcessor2>(stopping, stopAtWait);
                rowsTable = Model.AddTable<DbAuditLog2, Guid>(row => row.id, () => RaiseDuplicateKey("PK_AuditLogs2"), StoredFeedRecordTable.AuditLogs2);

                var configuration = new Mock<IAdapterConfiguration>();
                configuration.Setup(adapterConfiguration => adapterConfiguration.AuditLogFeedIntervalSeconds).Returns(30);
                configuration.Setup(adapterConfiguration => adapterConfiguration.EnableBatchManifest).Returns(enableBatchManifest);

                var rowsMapper = new Mock<IGeotabAuditDbAuditLog2ObjectMapper>();
                rowsMapper
                    .Setup(mapper => mapper.CreateEntities(It.IsAny<List<Audit>>()))
                    .Returns((List<Audit> audits) => audits.ConvertAll(audit => new DbAuditLog2 { id = RowIdOf(audit.Id.ToString()), GeotabId = audit.Id.ToString(), Comment = audit.Comment, DateTime = audit.DateTime.Value, RecordCreationTimeUtc = DateTime.UtcNow }));

                var rowsPersister = new Mock<IGenericEntityPersister<DbAuditLog2>>();
                rowsPersister
                    .Setup(persister => persister.PersistEntitiesToDatabaseAsync(It.IsAny<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>(),
                        It.IsAny<IEnumerable<DbAuditLog2>>(), It.IsAny<CancellationTokenSource>(), It.IsAny<Logging.LogLevel>(), It.IsAny<bool>(), It.IsAny<bool>()))
                    .Returns((IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> _, IEnumerable<DbAuditLog2> entities,
                        CancellationTokenSource _, Logging.LogLevel _, bool _, bool _) =>
                    {
                        if (writeFailures.TryDequeue(out var failure))
                        {
                            throw failure;
                        }
                        rowsTable.Write(entities);
                        WrittenEntities.AddRange(entities);
                        return Task.CompletedTask;
                    });

                var tracker = new Mock<IServiceTracker<DbOServiceTracking2>>();
                tracker
                    .Setup(serviceTracker => serviceTracker.GetAuditLogService2InfoAsync())
                    .ReturnsAsync(() => new DbOServiceTracking2 { LastProcessedFeedVersion = SavedFeedVersions.LastOrDefault() });
                tracker
                    .Setup(serviceTracker => serviceTracker.UpdateDbOServiceTrackingRecordAsync(It.IsAny<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>(),
                        AdapterService.AuditLogProcessor2, It.IsAny<DateTime?>(), It.IsAny<long?>()))
                    .Returns((IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> _, AdapterService _, DateTime? _, long? lastProcessedFeedVersion) =>
                    {
                        SavedFeedVersions.Add(lastProcessedFeedVersion);
                        return Task.CompletedTask;
                    });

                var context = new Mock<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>();
                context
                    .Setup(unitOfWorkContext => unitOfWorkContext.CreateUnitOfWork(Databases.AdapterDatabase))
                    .Returns(() => Model.CreateUnitOfWork());

                var recorder = new Mock<IGcapBatchManifestRecorder>(MockBehavior.Strict);
                recorder
                    .Setup(manifestRecorder => manifestRecorder.RecordInsertOnlyFeedBatchAsync(It.IsAny<IDatabaseUnitOfWorkContext>(), It.IsAny<GcapManifestEntry>(), It.IsAny<CancellationToken>()))
                    .Returns((IDatabaseUnitOfWorkContext _, GcapManifestEntry entry, CancellationToken _) =>
                    {
                        ManifestEntries.Add(entry);
                        return Task.CompletedTask;
                    });

                StateMachine.OnException = stopping.Cancel;
                processor = new AuditLogProcessor2(configuration.Object, Mock.Of<IAdapterEnvironment<DbOServiceTracking2>>(), Awaiter, Mock.Of<IExceptionHelper>(), rowsPersister.Object,
                    Feeder, rowsMapper.Object, Mock.Of<IMyGeotabAPIHelper>(), tracker.Object, StateMachine, context.Object, Model, recorder.Object,
                    Mock.Of<IGcapWriterStatusReporter>(MockBehavior.Strict), Mock.Of<IAdapterStopTokens>());
            }

            public CountingAwaiter<AuditLogProcessor2> Awaiter { get; }
            public List<PostgresException> DuplicateKeyErrorsRaised { get; } = new();
            public VersionedFeedFeeder<Audit> Feeder { get; } = new() { AdapterServiceType = AdapterService.AuditLogProcessor2 };
            public List<GcapManifestEntry> ManifestEntries { get; } = new();
            public StoredFeedRecordModel Model { get; } = new();
            public List<long?> SavedFeedVersions { get; } = new();
            public RecordingStateMachine StateMachine { get; } = new();
            public List<DbAuditLog2> WrittenEntities { get; } = new();

            /// <summary>
            /// The rows the model has committed, in order.
            /// </summary>
            public IReadOnlyList<DbAuditLog2> StoredRows => rowsTable.Committed;

            public List<string> StoredGeotabIds => StoredRows.Select(row => row.GeotabId).ToList();

            /// <summary>
            /// The GeotabIds each stored record lookup asked for, sorted, one list per lookup.
            /// </summary>
            public string[][] ReaderCallGeotabIds => Model.ReaderCalls.Select(call => call.Select(id => rowIdsByGeotabId.Single(entry => entry.Value == (Guid)id).Key).Order().ToArray()).ToArray();

            /// <summary>
            /// The row id of the record with <paramref name="geotabId"/>: the same each time it is mapped.
            /// </summary>
            public Guid RowIdOf(string geotabId) => rowIdsByGeotabId.TryGetValue(geotabId, out var id) ? id : rowIdsByGeotabId[geotabId] = Guid.NewGuid();

            /// <summary>
            /// Has the rows persister's next write fail with <paramref name="failure"/>, once.
            /// </summary>
            public void FailNextWrite(Exception failure) => writeFailures.Enqueue(failure);

            /// <summary>
            /// Runs the processor's loop directly, so that the test controls its stopping token.
            /// </summary>
            public Task RunAsync(CancellationToken testCancellationToken)
            {
                testCancellationToken.Register(stopping.Cancel);
                var executeAsync = typeof(BackgroundService).GetMethod("ExecuteAsync", BindingFlags.Instance | BindingFlags.NonPublic);
                return (Task)executeAsync.Invoke(processor, new object[] { stopping.Token });
            }

            PostgresException RaiseDuplicateKey(string constraintName)
            {
                var duplicateKey = UniqueViolation(constraintName);
                DuplicateKeyErrorsRaised.Add(duplicateKey);
                return duplicateKey;
            }
        }
    }
}
