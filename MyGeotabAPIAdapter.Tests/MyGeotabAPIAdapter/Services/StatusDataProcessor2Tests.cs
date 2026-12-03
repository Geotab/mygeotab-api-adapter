using Geotab.Checkmate.ObjectModel;
using Geotab.Checkmate.ObjectModel.Engine;
using Microsoft.Extensions.Time.Testing;
using Moq;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.Caches;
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
    /// Runs <see cref="StatusDataProcessor2"/> on stand-ins over several iterations of a simulated feed: what happens to a
    /// <see cref="StatusData"/> record whose diagnostic is not yet in the adapter database when its batch is processed. Such a
    /// record is held, and written once, with the first batch after its diagnostic arrives; the hold is bounded by age (on an
    /// active clock) and by count, and survives feed rollbacks, retried writes and records delivered again without a record
    /// being written twice.
    /// </summary>
    public class StatusDataProcessor2Tests
    {
        const long FeedVersionOfTheBatch = 100;
        static readonly Guid KnownDiagnosticGuid = new("6b0c2a52-3f5e-4c0e-9d0a-1c2b3d4e5f60");
        static readonly Guid NewDiagnosticGuid = new("7c1d3b63-4a6f-4d1f-8e1b-2d3c4e5f6071");
        static readonly Guid NeverArrivingDiagnosticGuid = new("7c1d3b63-4a6f-4d1f-8e1b-2d3c4e5f6072");
        static readonly Guid FloodDiagnosticGuid = new("7c1d3b63-4a6f-4d1f-8e1b-2d3c4e5f6073");
        static readonly DateTime RecordTime = new(2026, 11, 9, 12, 0, 0, DateTimeKind.Utc);

        static StatusData BuildStatusData(string id, Guid diagnosticGuid, DateTime? dateTime = null) => new()
        {
            Id = Id.Create(id),
            Data = 1,
            DateTime = dateTime ?? RecordTime,
            Device = new Go9 { Id = Id.Create("b1") },
            Diagnostic = new DataDiagnostic { Id = Id.Create(diagnosticGuid) }
        };

        // A foreign key violation as Npgsql reports it from the bulk insert: the one failure of a write that doesn't stop the
        // process. Its message holds nothing that the transaction retry policy matches.
        static PostgresException ForeignKeyViolation() => new("insert or update on table \"StatusData2\" violates foreign key constraint \"FK_StatusData2_Devices2\"", "ERROR", "ERROR", PostgresErrorCodes.ForeignKeyViolation, constraintName: "FK_StatusData2_Devices2");

        // A failure that the transaction retry policy retries.
        static Exception Deadlock() => new("Transaction (Process ID 52) was deadlocked on lock resources with another process and has been chosen as the deadlock victim. Rerun the transaction.");

        // A duplicate key as Npgsql reports it from the bulk insert. The transaction retry policy doesn't retry it, so these
        // tests aren't slowed by its waits; SQL Server's error is retried first, which the opt-in database tests cover.
        static PostgresException UniqueViolation(string constraintName) => new($"duplicate key value violates unique constraint \"{constraintName}\"", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation, constraintName: constraintName);

        // A lost connection as SqlClient reports it, which the transaction retry policy retries.
        static Exception TransportLevelError() => new("A transport-level error has occurred when receiving results from the server. (provider: TCP Provider, error: 0 - An existing connection was forcibly closed by the remote host.)");

        static string GuidStringOf(Guid diagnosticGuid) => new GeotabIdConverter(Mock.Of<IExceptionHelper>()).ToGuidString(Id.Create(diagnosticGuid));

        /// <summary>
        /// A record whose diagnostic is new reaches the adapter before <see cref="DiagnosticProcessor2"/> has written that
        /// diagnostic to the database. The diagnostic is written while the service waits after the record's batch. The
        /// record must still be written, once, and the saved feed version must end at its batch's version.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_ARecordWhoseDiagnosticReachesTheDatabaseAfterItsBatch_IsWrittenOnce()
        {
            var harness = new Harness(stopAtWait: 4);
            harness.Feeder.Add(FeedVersionOfTheBatch, BuildStatusData("a1", KnownDiagnosticGuid), BuildStatusData("a2", NewDiagnosticGuid));
            harness.Awaiter.OnWait = wait =>
            {
                if (wait == 1)
                {
                    harness.DiagnosticIdsInDatabase[NewDiagnosticGuid] = 2;
                }
            };

            await harness.RunAsync(TestContext.Current.CancellationToken);

            Assert.Empty(harness.StateMachine.HandledExceptions);
            Assert.Equal(new[] { "a1", "a2" }, harness.WrittenGeotabIds.Order());
            Assert.Equal(FeedVersionOfTheBatch, harness.SavedFeedVersions.Last());
        }

        /// <summary>
        /// A held record is written with the first batch after its diagnostic arrives, in that batch's write and its manifest
        /// entry, and every batch saves its own feed version.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_AHeldRecord_IsWrittenWithTheFirstBatchAfterItsDiagnosticArrives_InThatBatchsManifestEntry()
        {
            using var log = new LogLineCapture(typeof(StatusDataProcessor2));
            var harness = new Harness(stopAtWait: 3, enableBatchManifest: true);
            harness.Feeder.Add(100, BuildStatusData("a1", KnownDiagnosticGuid), BuildStatusData("a2", NewDiagnosticGuid));
            harness.Awaiter.OnWait = wait =>
            {
                if (wait == 1)
                {
                    harness.DiagnosticIdsInDatabase[NewDiagnosticGuid] = 2;
                    harness.Feeder.Add(200, BuildStatusData("a3", KnownDiagnosticGuid));
                }
            };

            await harness.RunAsync(TestContext.Current.CancellationToken);

            Assert.Empty(harness.StateMachine.HandledExceptions);
            Assert.Equal(new[] { new[] { "a1" }, new[] { "a3", "a2" } }, harness.WrittenBatches.Where(batch => batch.Count != 0).Select(batch => batch.ToArray()));
            Assert.Equal(new (long?, int)[] { (100, 1), (200, 2) }, harness.ManifestEntries.Select(entry => (entry.FeedVersion, entry.RecordCount)));
            Assert.Equal(new long?[] { 100, 200, 200 }, harness.SavedFeedVersions);
            Assert.Contains("INFO|1 StatusData record(s) refer to diagnostics not yet in the adapter database; they will be retried for up to 60 minutes of processing time.", log.Lines);
            Assert.Contains("INFO|1 StatusData record(s) whose diagnostics have arrived are written with this batch.", log.Lines);
        }

        /// <summary>
        /// The write of a held record fails once with a failure the transaction retry policy retries: the retry writes it,
        /// and it is written once. The retry committed the batch, so the feed is not rolled back after it.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_ATransientFailureRetriedByThePolicy_WritesTheHeldRecordOnce()
        {
            var harness = new Harness(stopAtWait: 3);
            harness.Feeder.Add(100, BuildStatusData("a1", NewDiagnosticGuid));
            harness.Awaiter.OnWait = wait =>
            {
                if (wait == 1)
                {
                    harness.DiagnosticIdsInDatabase[NewDiagnosticGuid] = 2;
                    harness.FailNextWrite(Deadlock());
                }
            };

            await harness.RunAsync(TestContext.Current.CancellationToken);

            Assert.Empty(harness.StateMachine.HandledExceptions);
            Assert.Equal(1, harness.FailedWrites);
            Assert.Equal(new[] { "a1" }, harness.WrittenGeotabIds);
            // The failed attempt set the rollback flag, but the retry's commit cleared it: the next iteration doesn't roll back.
            Assert.Empty(harness.Feeder.Rollbacks);
        }

        /// <summary>
        /// A MyGeotab connection failure after a batch is fetched and before it is written (here, from the device or
        /// diagnostic filter's first-time initialisation) leaves the batch uncommitted. The next iteration must roll the feed
        /// back to the saved version before it fetches, so that the batch is fetched again and written. Without the rollback,
        /// once connectivity was reported restored before that iteration began, the feed went on from the failed batch's
        /// version and the batch was lost.
        /// </summary>
        [Theory(Timeout = 30000)]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ExecuteAsync_AMyGeotabConnectionFailureBetweenTheFetchAndTheWrite_TheNextIterationRollsBackAndWritesTheBatch(bool failInTheDiagnosticFilter)
        {
            var failure = new MyGeotabConnectionException("MyGeotab could not be reached.");
            var harness = new Harness(stopAtWait: 3,
                deviceFilterer: failInTheDiagnosticFilter ? null : new FailingOnceDeviceFilterer(2, failure),
                diagnosticFilterer: failInTheDiagnosticFilter ? new FailingOnceDiagnosticFilterer(2, failure) : null);
            harness.Feeder.Add(100, BuildStatusData("a1", KnownDiagnosticGuid));
            harness.Awaiter.OnWait = wait =>
            {
                if (wait == 1)
                {
                    harness.Feeder.Add(200, BuildStatusData("a2", KnownDiagnosticGuid));
                }
            };
            // The service hands the failure to the state machine and goes on to its next iteration.
            harness.StateMachine.OnException = () => { };

            await harness.RunAsync(TestContext.Current.CancellationToken);

            Assert.Same(failure, Assert.Single(harness.StateMachine.HandledExceptions));
            Assert.Equal(new[] { NLogLogLevelName.Error }, harness.StateMachine.HandledLogLevels);
            Assert.Equal(new[] { "GetFeed", "GetFeed", "Rollback(100)", "GetFeed" }, harness.Feeder.Calls);
            Assert.Equal(new[] { "a1", "a2" }, harness.WrittenGeotabIds);
            Assert.Equal(new long?[] { 100, 200 }, harness.SavedFeedVersions);
        }

        /// <summary>
        /// The write of a held record fails with a foreign key violation: the record stays held. The rollback goes back to the
        /// saved version, which is its batch's version, so the record is kept and written once with the batch fetched again.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_AForeignKeyViolationWhenTheHeldRecordIsWritten_KeepsItHeld_AndItIsWrittenOnceAfterTheRollback()
        {
            var harness = new Harness(stopAtWait: 4);
            harness.Feeder.Add(100, BuildStatusData("a1", NewDiagnosticGuid), BuildStatusData("a2", KnownDiagnosticGuid));
            harness.Awaiter.OnWait = wait =>
            {
                if (wait == 1)
                {
                    harness.DiagnosticIdsInDatabase[NewDiagnosticGuid] = 2;
                    harness.Feeder.Add(200, BuildStatusData("a3", KnownDiagnosticGuid));
                    harness.FailNextWrite(ForeignKeyViolation());
                }
            };

            await harness.RunAsync(TestContext.Current.CancellationToken);

            Assert.Empty(harness.StateMachine.HandledExceptions);
            Assert.Equal(1, harness.FailedWrites);
            Assert.Equal(new[] { "a1", "a2", "a3" }, harness.WrittenGeotabIds.Order());
            Assert.Equal(new long?[] { 100 }, harness.Feeder.Rollbacks);
            Assert.Equal(200L, harness.SavedFeedVersions.Last());
        }

        /// <summary>
        /// A record held from a batch whose write fails with a foreign key violation: the rollback goes back to the version
        /// saved before that batch, and the batch fetched again, once the record's diagnostic has arrived, writes it once.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_AForeignKeyViolationInTheHeldRecordsOwnBatch_TheBatchFetchedAgainWritesItOnce()
        {
            var harness = new Harness(stopAtWait: 4);
            harness.Feeder.Add(100, BuildStatusData("a1", KnownDiagnosticGuid));
            harness.Awaiter.OnWait = wait =>
            {
                if (wait == 1)
                {
                    harness.Feeder.Add(200, BuildStatusData("a2", NewDiagnosticGuid), BuildStatusData("a3", KnownDiagnosticGuid));
                    harness.FailNextWrite(ForeignKeyViolation());
                }
                else if (wait == 2)
                {
                    harness.DiagnosticIdsInDatabase[NewDiagnosticGuid] = 2;
                }
            };

            await harness.RunAsync(TestContext.Current.CancellationToken);

            Assert.Empty(harness.StateMachine.HandledExceptions);
            Assert.Equal(1, harness.FailedWrites);
            Assert.Equal(new[] { "a1", "a2", "a3" }, harness.WrittenGeotabIds.Order());
            Assert.Equal(new long?[] { 100 }, harness.Feeder.Rollbacks);
        }

        /// <summary>
        /// A record held from the first batch, whose write fails with a foreign key violation before any feed version was
        /// saved: the feed starts over, and the feed fetched again, once the record's diagnostic has arrived, writes it once.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_AForeignKeyViolationWithNoSavedFeedVersion_TheFeedFetchedAgainWritesTheHeldRecordOnce()
        {
            var harness = new Harness(stopAtWait: 3);
            harness.Feeder.Add(100, BuildStatusData("a1", NewDiagnosticGuid), BuildStatusData("a2", KnownDiagnosticGuid));
            harness.FailNextWrite(ForeignKeyViolation());
            harness.Awaiter.OnWait = wait =>
            {
                if (wait == 1)
                {
                    harness.DiagnosticIdsInDatabase[NewDiagnosticGuid] = 2;
                }
            };

            await harness.RunAsync(TestContext.Current.CancellationToken);

            Assert.Empty(harness.StateMachine.HandledExceptions);
            Assert.Equal(1, harness.FailedWrites);
            Assert.Equal(new[] { "a1", "a2" }, harness.WrittenGeotabIds.Order());
            Assert.Equal(new long?[] { null }, harness.Feeder.Rollbacks);
        }

        /// <summary>
        /// A record held from a batch whose write fails with a foreign key violation, after the saved version: the rollback
        /// drops it, since the feed fetches it again. Here the refetch takes two batches: the record's diagnostic arrives
        /// before the first, and its copy comes only with the second. Kept, it would be written with the first batch, and its
        /// copy again with the second.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_TheRollbackDropsARecordHeldFromABatchAfterTheSavedVersion_SoARefetchOverTwoBatchesWritesItOnce()
        {
            var harness = new Harness(stopAtWait: 3);
            harness.Feeder.Add(100, BuildStatusData("a1", KnownDiagnosticGuid));
            harness.Awaiter.OnWait = wait =>
            {
                if (wait == 1)
                {
                    harness.Feeder.Add(200, BuildStatusData("a2", KnownDiagnosticGuid));
                    harness.Feeder.Add(300, BuildStatusData("h1", NewDiagnosticGuid));
                    harness.FailNextWrite(ForeignKeyViolation());
                }
                else if (wait == 2)
                {
                    // From now on the feed returns one record a batch: the refetch from version 100 takes two batches.
                    harness.DiagnosticIdsInDatabase[NewDiagnosticGuid] = 2;
                    harness.Feeder.BatchSize = 1;
                }
            };

            await harness.RunAsync(TestContext.Current.CancellationToken);

            Assert.Empty(harness.StateMachine.HandledExceptions);
            Assert.Equal(1, harness.FailedWrites);
            Assert.Equal(new long?[] { 100 }, harness.Feeder.Rollbacks);
            Assert.Equal(new[] { new[] { "a1" }, new[] { "a2" }, new[] { "h1" } }, harness.WrittenBatches.Where(batch => batch.Count != 0).Select(batch => batch.ToArray()));
            Assert.Equal(new long?[] { 100, 200, 300 }, harness.SavedFeedVersions);
        }

        /// <summary>
        /// After connectivity is restored, the feed rolls back to the saved version. A record held from a batch at that
        /// version is kept, since the feed won't deliver it again, and written once its diagnostic arrives.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_TheRollbackAfterConnectivityIsRestored_KeepsTheRecordsHeldFromBatchesAtTheSavedVersion()
        {
            var harness = new Harness(stopAtWait: 3);
            harness.Feeder.Add(100, BuildStatusData("a1", NewDiagnosticGuid), BuildStatusData("a2", KnownDiagnosticGuid));
            harness.Awaiter.OnWait = wait =>
            {
                if (wait == 1)
                {
                    harness.Awaiter.RestoreConnectivityBeforeNextIteration = true;
                    harness.DiagnosticIdsInDatabase[NewDiagnosticGuid] = 2;
                }
            };

            await harness.RunAsync(TestContext.Current.CancellationToken);

            Assert.Empty(harness.StateMachine.HandledExceptions);
            Assert.Equal(new long?[] { 100 }, harness.Feeder.Rollbacks);
            Assert.Equal(new[] { "a1", "a2" }, harness.WrittenGeotabIds.Order());
        }

        /// <summary>
        /// A held record that the feed delivers again, once its diagnostic has arrived, is written once: from its new copy,
        /// and not also from the buffer.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_AHeldRecordDeliveredAgainOnceItsDiagnosticResolves_IsWrittenOnce()
        {
            var harness = new Harness(stopAtWait: 3);
            harness.Feeder.Add(100, BuildStatusData("a1", NewDiagnosticGuid));
            harness.Awaiter.OnWait = wait =>
            {
                if (wait == 1)
                {
                    harness.DiagnosticIdsInDatabase[NewDiagnosticGuid] = 2;
                    harness.Feeder.Add(200, BuildStatusData("a1", NewDiagnosticGuid));
                }
            };

            await harness.RunAsync(TestContext.Current.CancellationToken);

            Assert.Empty(harness.StateMachine.HandledExceptions);
            Assert.Equal(new[] { "a1" }, harness.WrittenGeotabIds);
        }

        /// <summary>
        /// A held record that the feed delivers again while its diagnostic is still unknown keeps the age of its first copy:
        /// it reaches the age bound 60 active minutes after the first copy was held, not after the second.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_AHeldRecordDeliveredAgainWhileStillUnresolved_KeepsItsAge()
        {
            using var log = new LogLineCapture(typeof(StatusDataProcessor2));
            // Iteration n runs at 2(n - 1) active minutes: the first copy is held at 0, the second arrives at 30, and the
            // record reaches the age bound in iteration 31, at 60.
            var harness = new Harness(stopAtWait: 31);
            harness.Feeder.Add(100, BuildStatusData("a1", NeverArrivingDiagnosticGuid));
            harness.Awaiter.OnWait = wait =>
            {
                harness.Time.Advance(TimeSpan.FromMinutes(2));
                if (wait == 15)
                {
                    harness.Feeder.Add(200, BuildStatusData("a1", NeverArrivingDiagnosticGuid));
                }
            };

            await harness.RunAsync(TestContext.Current.CancellationToken);

            Assert.Empty(harness.StateMachine.HandledExceptions);
            Assert.Empty(harness.WrittenGeotabIds);
            Assert.Single(log.Lines, line => line.StartsWith("WARN|Could not process StatusData with GeotabId 'a1'", StringComparison.Ordinal) && line.EndsWith("could not be found within 60 minutes of processing time. Record skipped.", StringComparison.Ordinal));
        }

        /// <summary>
        /// A record held for 60 active minutes whose diagnostic arrives in that iteration is written once, and not also
        /// skipped by the age bound.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_AHeldRecordWhoseDiagnosticArrivesAsItReachesTheAgeBound_IsWrittenOnce_AndNotSkipped()
        {
            using var log = new LogLineCapture(typeof(StatusDataProcessor2));
            var harness = new Harness(stopAtWait: 32);
            harness.Feeder.Add(100, BuildStatusData("a1", NewDiagnosticGuid));
            harness.Awaiter.OnWait = wait =>
            {
                harness.Time.Advance(TimeSpan.FromMinutes(2));
                if (wait == 30)
                {
                    harness.DiagnosticIdsInDatabase[NewDiagnosticGuid] = 2;
                }
            };

            await harness.RunAsync(TestContext.Current.CancellationToken);

            Assert.Empty(harness.StateMachine.HandledExceptions);
            Assert.Equal(new[] { "a1" }, harness.WrittenGeotabIds);
            Assert.DoesNotContain(log.Lines, line => line.StartsWith("WARN|", StringComparison.Ordinal));
        }

        /// <summary>
        /// A record held for 60 active minutes is skipped with a warning, and its diagnostic given up on: a later record of
        /// that diagnostic is skipped at once. Once the diagnostic arrives, its next record is written.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_AHeldRecordReachingTheAgeBound_IsSkipped_AndItsDiagnosticGivenUpOnUntilItArrives()
        {
            using var log = new LogLineCapture(typeof(StatusDataProcessor2));
            var harness = new Harness(stopAtWait: 33);
            harness.Feeder.Add(100, BuildStatusData("a1", NewDiagnosticGuid));
            harness.Awaiter.OnWait = wait =>
            {
                harness.Time.Advance(TimeSpan.FromMinutes(2));
                if (wait == 31)
                {
                    harness.Feeder.Add(200, BuildStatusData("a2", NewDiagnosticGuid));
                }
                else if (wait == 32)
                {
                    harness.DiagnosticIdsInDatabase[NewDiagnosticGuid] = 2;
                    harness.Feeder.Add(300, BuildStatusData("a3", NewDiagnosticGuid));
                }
            };

            await harness.RunAsync(TestContext.Current.CancellationToken);

            Assert.Empty(harness.StateMachine.HandledExceptions);
            Assert.Equal(new[] { "a3" }, harness.WrittenGeotabIds);
            Assert.Single(log.Lines, line => line.StartsWith("WARN|Could not process StatusData with GeotabId 'a1'", StringComparison.Ordinal) && line.EndsWith("could not be found within 60 minutes of processing time. Record skipped.", StringComparison.Ordinal));
            Assert.Single(log.Lines, line => line.StartsWith("WARN|Could not process StatusData with GeotabId 'a2'", StringComparison.Ordinal) && line.EndsWith("its diagnostic was given up on, and its records are skipped until it arrives or until 60 minutes of processing time pass without its records. Record skipped.", StringComparison.Ordinal));
        }

        /// <summary>
        /// A long pause between two iterations (a maintenance pause, an outage) counts as at most two minutes on the active
        /// clock, so a held record whose diagnostic arrives in the minute after the pause is written, not skipped.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_ALongPauseBetweenIterations_DoesNotExpireAHeldRecordWhoseDiagnosticArrivesAfterIt()
        {
            using var log = new LogLineCapture(typeof(StatusDataProcessor2));
            var harness = new Harness(stopAtWait: 3);
            harness.Feeder.Add(100, BuildStatusData("a1", NewDiagnosticGuid));
            harness.Awaiter.OnWait = wait =>
            {
                if (wait == 1)
                {
                    harness.Time.Advance(TimeSpan.FromHours(5));
                }
                else if (wait == 2)
                {
                    harness.Time.Advance(TimeSpan.FromMinutes(1));
                    harness.DiagnosticIdsInDatabase[NewDiagnosticGuid] = 2;
                }
            };

            await harness.RunAsync(TestContext.Current.CancellationToken);

            Assert.Empty(harness.StateMachine.HandledExceptions);
            Assert.Equal(new[] { "a1" }, harness.WrittenGeotabIds);
            Assert.DoesNotContain(log.Lines, line => line.StartsWith("WARN|", StringComparison.Ordinal));
        }

        /// <summary>
        /// A flood of records of one new diagnostic past the capacity bound gives that diagnostic up: its records are skipped,
        /// with one warning, and so is its next record. A record of another diagnostic, held before the flood, survives it
        /// and is written once its diagnostic arrives.
        /// </summary>
        [Fact(Timeout = 60000)]
        public async Task ExecuteAsync_AFloodOfOneDiagnosticPastTheCapacityBound_GivesItUp_AndAnotherDiagnosticsHeldRecordIsWritten()
        {
            using var log = new LogLineCapture(typeof(StatusDataProcessor2));
            var floodCount = UnresolvedDiagnosticRecordBuffer<StatusData>.Capacity + 1;
            var harness = new Harness(stopAtWait: 3);
            harness.Feeder.Add(100, BuildStatusData("g1", NewDiagnosticGuid));
            harness.Awaiter.OnWait = wait =>
            {
                if (wait == 1)
                {
                    harness.Feeder.Add(200, Enumerable.Range(0, floodCount).Select(index => BuildStatusData($"f{index}", FloodDiagnosticGuid, RecordTime.AddSeconds(index))).ToArray());
                }
                else if (wait == 2)
                {
                    harness.DiagnosticIdsInDatabase[NewDiagnosticGuid] = 2;
                    harness.Feeder.Add(300, BuildStatusData("f-late", FloodDiagnosticGuid));
                }
            };

            await harness.RunAsync(TestContext.Current.CancellationToken);

            Assert.Empty(harness.StateMachine.HandledExceptions);
            Assert.Equal(new[] { "g1" }, harness.WrittenGeotabIds);
            Assert.Single(log.Lines, line => line.StartsWith($"WARN|{floodCount} StatusData record(s) whose Diagnostic.Id '{Id.Create(FloodDiagnosticGuid)}' could not be found were skipped", StringComparison.Ordinal));
            Assert.Single(log.Lines, line => line.StartsWith("WARN|Could not process StatusData with GeotabId 'f-late'", StringComparison.Ordinal) && line.Contains("given up on", StringComparison.Ordinal));
            // The flood's records were skipped in the iteration that held them: only g1 is reported as held.
            Assert.Equal(new[] { "INFO|1 StatusData record(s) refer to diagnostics not yet in the adapter database; they will be retried for up to 60 minutes of processing time." }, log.Lines.Where(line => line.Contains("refer to diagnostics not yet", StringComparison.Ordinal)));
        }

        /// <summary>
        /// Every iteration registers every held record's diagnostic with the tracker of unknown diagnostic Ids, not only the
        /// iteration that held it: that is what wakes DiagnosticProcessor2 early.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_EveryIteration_RegistersTheDiagnosticOfEveryHeldRecordWithTheTracker()
        {
            var harness = new Harness(stopAtWait: 3);
            harness.Feeder.Add(100, BuildStatusData("a1", NeverArrivingDiagnosticGuid), BuildStatusData("a2", KnownDiagnosticGuid));

            await harness.RunAsync(TestContext.Current.CancellationToken);

            Assert.Equal(3, harness.UnknownDiagnosticIdTracker.Registrations.Count);
            Assert.All(harness.UnknownDiagnosticIdTracker.Registrations, registration => Assert.Equal(new[] { GuidStringOf(NeverArrivingDiagnosticGuid) }, registration));
        }

        /// <summary>
        /// With interval sampling configured for the new diagnostic, a held record that the sampler kept is written when its
        /// diagnostic arrives. Sampled again, it would be dropped: the sampler remembers the time of the last record it kept.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_WithIntervalSampling_AHeldRecordIsWrittenWhenItsDiagnosticArrives_WithoutBeingSampledAgain()
        {
            var harness = new Harness(stopAtWait: 3,
                configure: configuration =>
                {
                    configuration.Setup(adapterConfiguration => adapterConfiguration.EnableMinimunIntervalSamplingForStatusData).Returns(true);
                    configuration.Setup(adapterConfiguration => adapterConfiguration.MinimumIntervalSamplingDiagnosticsList).Returns(Id.Create(NewDiagnosticGuid).ToString());
                    configuration.Setup(adapterConfiguration => adapterConfiguration.MinimumIntervalSamplingIntervalSeconds).Returns(60);
                },
                sampler: configuration => new MinimumIntervalSampler<StatusData>(configuration, new GeotabDateTimeProviderComparer<LogRecord>(), new GeotabDateTimeProviderComparer<StatusData>(), Mock.Of<IMyGeotabAPIHelper>()));
            harness.Feeder.Add(100, BuildStatusData("x1", NewDiagnosticGuid));
            harness.Awaiter.OnWait = wait =>
            {
                if (wait == 1)
                {
                    harness.DiagnosticIdsInDatabase[NewDiagnosticGuid] = 2;
                    // Within the sampling interval of x1: the sampler drops it, which shows it is at work.
                    harness.Feeder.Add(200, BuildStatusData("x2", NewDiagnosticGuid, RecordTime.AddSeconds(30)));
                }
            };

            await harness.RunAsync(TestContext.Current.CancellationToken);

            Assert.Empty(harness.StateMachine.HandledExceptions);
            Assert.Equal(new[] { "x1" }, harness.WrittenGeotabIds);
        }

        /// <summary>
        /// The forced refresh of the database cache of diagnostic Ids runs at most once a minute, however many iterations hold
        /// records meanwhile.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_TheForcedCacheRefresh_RunsAtMostOnceAMinute()
        {
            var harness = new Harness(stopAtWait: 4);
            harness.Feeder.Add(100, BuildStatusData("a1", NeverArrivingDiagnosticGuid));
            var refreshesAtEachWait = new List<int>();
            harness.Awaiter.OnWait = wait =>
            {
                refreshesAtEachWait.Add(harness.ForcedCacheRefreshes);
                harness.Time.Advance(TimeSpan.FromSeconds(wait == 1 ? 30 : 31));
            };

            await harness.RunAsync(TestContext.Current.CancellationToken);

            // At 0 s, 30 s (not due), 61 s (due), 92 s (not due).
            Assert.Equal(new[] { 1, 1, 2, 2 }, refreshesAtEachWait);
        }

        /// <summary>
        /// Batches whose records all resolve, with nothing held, neither force a refresh of the database cache of diagnostic
        /// Ids nor call the tracker of unknown diagnostic Ids.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_FullyResolvedBatchesWithNothingHeld_NeitherForceACacheRefreshNorCallTheTracker()
        {
            var harness = new Harness(stopAtWait: 3);
            harness.Feeder.Add(100, BuildStatusData("a1", KnownDiagnosticGuid));
            harness.Awaiter.OnWait = wait =>
            {
                if (wait == 1)
                {
                    harness.Feeder.Add(200, BuildStatusData("a2", KnownDiagnosticGuid));
                }
            };

            await harness.RunAsync(TestContext.Current.CancellationToken);

            Assert.Equal(new[] { "a1", "a2" }, harness.WrittenGeotabIds);
            Assert.Equal(0, harness.ForcedCacheRefreshes);
            Assert.Empty(harness.UnknownDiagnosticIdTracker.Registrations);
        }

        /// <summary>
        /// A stop warns of the held records it drops for good: those from batches at or before the last saved feed version.
        /// One from a batch whose write failed, after that version, is fetched again after a restart, so it isn't counted.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task StopAsync_WithRecordsHeld_WarnsOfThoseFromBatchesAtOrBeforeTheSavedFeedVersionOnly()
        {
            using var log = new LogLineCapture(typeof(StatusDataProcessor2));
            var harness = new Harness(stopAtWait: 2);
            harness.Feeder.Add(100, BuildStatusData("a1", NeverArrivingDiagnosticGuid), BuildStatusData("a2", KnownDiagnosticGuid));
            harness.Awaiter.OnWait = wait =>
            {
                if (wait == 1)
                {
                    harness.Feeder.Add(200, BuildStatusData("a3", NewDiagnosticGuid), BuildStatusData("a4", KnownDiagnosticGuid));
                    harness.FailNextWrite(ForeignKeyViolation());
                }
            };
            await harness.RunAsync(TestContext.Current.CancellationToken);

            await harness.Processor.StopAsync(CancellationToken.None);

            Assert.Empty(harness.StateMachine.HandledExceptions);
            Assert.Equal(new[] { "a2" }, harness.WrittenGeotabIds);
            Assert.Single(log.Lines, line => line.StartsWith("WARN|", StringComparison.Ordinal) && line.Contains("waiting for their diagnostics", StringComparison.Ordinal));
            Assert.Contains("WARN|1 StatusData record(s) waiting for their diagnostics are dropped by this stop and will not be fetched again.", log.Lines);
        }

        /// <summary>
        /// A started service, stopped while its loop is parked and stays parked past the stop's time (as the host's shutdown
        /// timeout can leave it): the stop doesn't read the buffer, which the loop may still use, and warns that any held
        /// records are dropped, without counting them.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task StopAsync_BeforeTheLoopHasEnded_WarnsThatHeldRecordsAreDropped_WithoutCountingThem()
        {
            using var log = new LogLineCapture(typeof(StatusDataProcessor2));
            var harness = new Harness(stopAtWait: int.MaxValue);
            harness.Feeder.Add(100, BuildStatusData("a1", NeverArrivingDiagnosticGuid), BuildStatusData("a2", KnownDiagnosticGuid));
            var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new SemaphoreSlim(0);
            harness.Awaiter.HoldAtWait = (_, _) =>
            {
                parked.TrySetResult();
                // Ignores the stopping token, so the loop stays parked through the stop.
                return release.WaitAsync();
            };

            await harness.Processor.StartAsync(TestContext.Current.CancellationToken);
            await parked.Task.WaitAsync(TestContext.Current.CancellationToken);
            using (var stopTimeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(200)))
            {
                await harness.Processor.StopAsync(stopTimeout.Token);
            }
            var linesAtStop = log.Lines.ToList();
            var loopEndedAtStop = harness.Processor.ExecuteTask.IsCompleted;
            release.Release();
            await harness.Processor.ExecuteTask.WaitAsync(TestContext.Current.CancellationToken);

            Assert.False(loopEndedAtStop);
            Assert.Equal(new[] { "a2" }, harness.WrittenGeotabIds);
            Assert.Single(linesAtStop, line => line.StartsWith("WARN|", StringComparison.Ordinal) && line.EndsWith(" stopped before its loop had ended: any StatusData records waiting for their diagnostics are dropped by this stop; their number was not read.", StringComparison.Ordinal));
            Assert.DoesNotContain(linesAtStop, line => line.Contains("are dropped by this stop and will not be fetched again", StringComparison.Ordinal));
        }

        /// <summary>
        /// A started service, stopped while its loop is parked: the stop ends the loop, then warns of the held records it
        /// drops for good.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task StopAsync_AfterTheLoopHasEnded_WarnsOfTheHeldRecordsItDrops()
        {
            using var log = new LogLineCapture(typeof(StatusDataProcessor2));
            var harness = new Harness(stopAtWait: int.MaxValue);
            harness.Feeder.Add(100, BuildStatusData("a1", NeverArrivingDiagnosticGuid), BuildStatusData("a2", KnownDiagnosticGuid));
            var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            harness.Awaiter.HoldAtWait = (_, stoppingToken) =>
            {
                parked.TrySetResult();
                // Ends with the stopping token, so the stop ends the loop.
                return Task.Delay(Timeout.Infinite, stoppingToken);
            };

            await harness.Processor.StartAsync(TestContext.Current.CancellationToken);
            await parked.Task.WaitAsync(TestContext.Current.CancellationToken);
            await harness.Processor.StopAsync(TestContext.Current.CancellationToken);

            Assert.True(harness.Processor.ExecuteTask.IsCompleted);
            Assert.Equal(new[] { "a2" }, harness.WrittenGeotabIds);
            Assert.Contains("WARN|1 StatusData record(s) waiting for their diagnostics are dropped by this stop and will not be fetched again.", log.Lines);
            Assert.DoesNotContain(log.Lines, line => line.Contains("stopped before its loop had ended", StringComparison.Ordinal));
        }

        /// <summary>
        /// A fatal exception warns of the held records the process loses, before it is handed to the state machine, which
        /// stops the process: those from batches at or before the last saved feed version.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_AFatalException_WarnsOfTheHeldRecordsLost_BeforeHandingItToTheStateMachine()
        {
            using var log = new LogLineCapture(typeof(StatusDataProcessor2));
            var harness = new Harness(stopAtWait: 3);
            harness.Feeder.Add(100, BuildStatusData("a1", NeverArrivingDiagnosticGuid), BuildStatusData("a2", KnownDiagnosticGuid));
            harness.Awaiter.OnWait = wait =>
            {
                if (wait == 1)
                {
                    harness.Feeder.Add(200, BuildStatusData("a3", NewDiagnosticGuid), BuildStatusData("a4", KnownDiagnosticGuid));
                    harness.FailNextWrite(new InvalidOperationException("The write failed for a reason that no retry can fix."));
                }
            };
            List<string> linesWhenHandled = null;
            harness.StateMachine.OnException = () =>
            {
                linesWhenHandled = log.Lines.ToList();
                harness.Stop();
            };

            await harness.RunAsync(TestContext.Current.CancellationToken);

            Assert.Single(harness.StateMachine.HandledExceptions);
            Assert.NotNull(linesWhenHandled);
            Assert.Contains("WARN|1 StatusData record(s) waiting for their diagnostics will be lost: the process is stopping.", linesWhenHandled);
        }

        /// <summary>
        /// MyGeotab sends a record again, changed, after it was stored: the write of its batch fails on the duplicate key. The
        /// record is skipped, keeping its stored row, location row and metadata row as they are, and the rest of its batch is
        /// written, with its manifest entry and feed version. Before, the failure stopped the adapter, and the batch, fetched
        /// again after every restart, stopped it again.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_ARecordSentAgainAfterItWasStored_IsSkipped_AndTheRestOfItsBatchIsWritten()
        {
            using var log = new LogLineCapture(typeof(StatusDataProcessor2));
            var harness = new Harness(stopAtWait: 3, enableBatchManifest: true, storedRowsModel: true);
            harness.Feeder.Add(100, BuildStatusData("a1", KnownDiagnosticGuid));
            harness.Awaiter.OnWait = wait =>
            {
                if (wait == 1)
                {
                    var changed = BuildStatusData("a1", KnownDiagnosticGuid);
                    changed.Data = 2;
                    harness.Feeder.Add(200, changed, BuildStatusData("a2", KnownDiagnosticGuid));
                }
            };

            await harness.RunAsync(TestContext.Current.CancellationToken);

            Assert.Empty(harness.StateMachine.HandledExceptions);
            Assert.Equal(new[] { "a1", "a2" }, harness.StoredGeotabIds);
            // The stored row is the one first written.
            var storedA1 = harness.StoredRows.Single(row => row.GeotabId == "a1");
            Assert.Same(harness.WrittenEntities.First(row => row.GeotabId == "a1"), storedA1);
            Assert.Equal(1, storedA1.Data);
            Assert.Equal(new[] { harness.RowIdOf("a1"), harness.RowIdOf("a2") }, harness.StoredLocationIds);
            Assert.Equal(new[] { harness.RowIdOf("a1"), harness.RowIdOf("a2") }, harness.StoredMetadataEntityIds);
            Assert.Equal(new (long?, int)[] { (100, 1), (200, 1) }, harness.ManifestEntries.Select(entry => (entry.FeedVersion, entry.RecordCount)));
            Assert.Equal(200L, harness.SavedFeedVersions.Last());
            Assert.Empty(harness.Feeder.Rollbacks);
            Assert.Equal(new[] { new[] { "a1", "a2" } }, harness.ReaderCallGeotabIds);
            Assert.Contains("INFO|The write of a batch of 2 StatusData record(s) failed on a duplicate key. Checking which of them are already in the adapter database's StatusData2 table, to write the others.", log.Lines);
            Assert.Contains("WARN|1 of 2 StatusData records were already in the database and were skipped (MyGeotab sent them again); the others were written. Skipped: a1.", log.Lines);
        }

        /// <summary>
        /// The database applies a batch's commit but reports it as failed, and the transaction retry policy retries the write:
        /// the retry finds the batch's own rows. Every record is skipped, nothing is written again, and the batch's feed
        /// version is saved. Before, the retry's duplicate key stopped the adapter.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_ACommitAppliedButReportedFailed_IsNotWrittenAgain_AndItsFeedVersionIsSaved()
        {
            using var log = new LogLineCapture(typeof(StatusDataProcessor2));
            var harness = new Harness(stopAtWait: 2, enableBatchManifest: true, storedRowsModel: true);
            harness.Feeder.Add(100, BuildStatusData("a1", KnownDiagnosticGuid), BuildStatusData("a2", KnownDiagnosticGuid));
            harness.FailNextCommitAfterApplying(TransportLevelError());

            await harness.RunAsync(TestContext.Current.CancellationToken);

            Assert.Empty(harness.StateMachine.HandledExceptions);
            Assert.Equal(new[] { "a1", "a2" }, harness.StoredGeotabIds.Order());
            Assert.Equal(new[] { "a1", "a2" }, harness.WrittenGeotabIds.Order());
            // The applied attempt's entry only.
            Assert.Equal(new (long?, int)[] { (100, 2) }, harness.ManifestEntries.Select(entry => (entry.FeedVersion, entry.RecordCount)));
            Assert.Equal(100L, harness.SavedFeedVersions.Last());
            Assert.Empty(harness.Feeder.Rollbacks);
            // The feed's batch holds its records in no set order.
            const string allSkipped = "WARN|All 2 StatusData records in this batch were already in the database (MyGeotab sent them again, or an earlier attempt was committed although it was reported as failed) and were skipped. Skipped: ";
            Assert.Contains(log.Lines, line => line == allSkipped + "a1, a2." || line == allSkipped + "a2, a1.");
        }

        /// <summary>
        /// The recovery's own commit is applied but reported as failed, and the policy retries the recovery: its lookup, run
        /// again in the retried attempt, finds the record the recovery wrote, which is not written again.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_TheRecoverysOwnCommitAppliedButReportedFailed_IsNotWrittenAgain()
        {
            var harness = new Harness(stopAtWait: 3, enableBatchManifest: true, storedRowsModel: true);
            harness.Feeder.Add(100, BuildStatusData("a1", KnownDiagnosticGuid));
            harness.Awaiter.OnWait = wait =>
            {
                if (wait == 1)
                {
                    harness.Feeder.Add(200, BuildStatusData("a1", KnownDiagnosticGuid), BuildStatusData("a2", KnownDiagnosticGuid));
                    // The batch's first write fails before its commit, so the next commit to run is the recovery's.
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
        /// The recovery's write fails on a duplicate key again (here, because the lookup missed the conflict): there is one
        /// recovery only, and its failure stops the adapter, as any failure of a write did before.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_ADuplicateKeyAgainAfterTheRecovery_IsFatal_AsBefore()
        {
            var harness = new Harness(stopAtWait: 3, storedRowsModel: true);
            harness.Model.ReaderReturnsNothing = true;
            harness.Feeder.Add(100, BuildStatusData("a1", KnownDiagnosticGuid));
            harness.Awaiter.OnWait = wait =>
            {
                if (wait == 1)
                {
                    harness.Feeder.Add(200, BuildStatusData("a1", KnownDiagnosticGuid), BuildStatusData("a2", KnownDiagnosticGuid));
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
        /// After a failed recovery, the batch isn't saved: with the state machine letting the service go on (as the test
        /// harness can), the next iteration rolls back to the saved feed version, as it does after any failed write.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_AFailedRecovery_LeavesTheBatchUnsaved_SoTheNextIterationRollsBack()
        {
            var harness = new Harness(stopAtWait: 3, storedRowsModel: true);
            harness.Model.ReaderReturnsNothing = true;
            harness.StateMachine.OnException = () => { };
            harness.Feeder.Add(100, BuildStatusData("a1", KnownDiagnosticGuid));
            harness.Awaiter.OnWait = wait =>
            {
                if (wait == 1)
                {
                    harness.Feeder.Add(200, BuildStatusData("a1", KnownDiagnosticGuid), BuildStatusData("a2", KnownDiagnosticGuid));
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
            var harness = new Harness(stopAtWait: 2, storedRowsModel: true);
            harness.Feeder.Add(100, BuildStatusData("a1", KnownDiagnosticGuid));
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
            var harness = new Harness(stopAtWait: 3, enableBatchManifest: true, storedRowsModel: true);
            harness.Feeder.Add(100, BuildStatusData("a1", KnownDiagnosticGuid));
            harness.Awaiter.OnWait = wait =>
            {
                if (wait == 1)
                {
                    harness.Feeder.Add(200, BuildStatusData("a2", KnownDiagnosticGuid));
                }
                else if (wait == 2)
                {
                    harness.Feeder.Add(300, BuildStatusData("a3", KnownDiagnosticGuid));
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
            var harness = new Harness(stopAtWait: 2, enableBatchManifest: true, storedRowsModel: true);
            harness.Feeder.Add(100, BuildStatusData("a1", KnownDiagnosticGuid));
            harness.Awaiter.OnWait = wait =>
            {
                if (wait == 1)
                {
                    harness.Feeder.Add(200, BuildStatusData("a1", KnownDiagnosticGuid, RecordTime.AddMinutes(-30)), BuildStatusData("a2", KnownDiagnosticGuid, RecordTime.AddMinutes(1)), BuildStatusData("a3", KnownDiagnosticGuid, RecordTime.AddMinutes(2)));
                }
            };

            await harness.RunAsync(TestContext.Current.CancellationToken);

            Assert.Empty(harness.StateMachine.HandledExceptions);
            var written = harness.StoredRows.Where(row => row.GeotabId is "a2" or "a3").ToList();
            var stream = GcapStreamCatalog.GetByTableName("StatusData2");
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
        /// A held record whose Id is already stored, written from the buffer once its diagnostic arrives: it is skipped, and
        /// it leaves the buffer, so that no later batch writes it, or looks it up, again.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_AHeldRecordAlreadyStored_IsSkipped_AndLeavesTheBuffer()
        {
            var harness = new Harness(stopAtWait: 5, storedRowsModel: true);
            harness.Feeder.Add(100, BuildStatusData("a1", KnownDiagnosticGuid));
            harness.Awaiter.OnWait = wait =>
            {
                if (wait == 1)
                {
                    // Sent again, with a diagnostic not yet in the adapter database: held.
                    harness.Feeder.Add(200, BuildStatusData("a1", NewDiagnosticGuid));
                }
                else if (wait == 2)
                {
                    harness.DiagnosticIdsInDatabase[NewDiagnosticGuid] = 2;
                    harness.Feeder.Add(300, BuildStatusData("a3", KnownDiagnosticGuid));
                }
            };

            await harness.RunAsync(TestContext.Current.CancellationToken);

            Assert.Empty(harness.StateMachine.HandledExceptions);
            Assert.Equal(new[] { "a1", "a3" }, harness.StoredGeotabIds);
            Assert.Same(harness.WrittenEntities.First(row => row.GeotabId == "a1"), harness.StoredRows[0]);
            Assert.Equal(new[] { new[] { "a1", "a3" } }, harness.ReaderCallGeotabIds);
            // Registered while held (the second iteration) only.
            Assert.Equal(new[] { new[] { GuidStringOf(NewDiagnosticGuid) } }, harness.UnknownDiagnosticIdTracker.Registrations.Select(registration => registration.ToArray()));
            Assert.Equal(new long?[] { 100, 200, 300, 300, 300 }, harness.SavedFeedVersions);
        }

        /// <summary>
        /// A record sent again in the batch that writes a held record: the record is skipped, and the held record is written,
        /// once.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_ARecordSentAgainInTheBatchThatWritesAHeldRecord_TheHeldRecordIsWrittenOnce()
        {
            var harness = new Harness(stopAtWait: 3, storedRowsModel: true);
            harness.Feeder.Add(100, BuildStatusData("a1", KnownDiagnosticGuid), BuildStatusData("a2", NewDiagnosticGuid));
            harness.Awaiter.OnWait = wait =>
            {
                if (wait == 1)
                {
                    harness.DiagnosticIdsInDatabase[NewDiagnosticGuid] = 2;
                    harness.Feeder.Add(200, BuildStatusData("a1", KnownDiagnosticGuid));
                }
            };

            await harness.RunAsync(TestContext.Current.CancellationToken);

            Assert.Empty(harness.StateMachine.HandledExceptions);
            Assert.Equal(new[] { "a1", "a2" }, harness.StoredGeotabIds);
            Assert.Equal(new[] { "a1", "a2" }, harness.WrittenGeotabIds);
            Assert.Equal(200L, harness.SavedFeedVersions.Last());
        }

        /// <summary>
        /// A batch made only of records already stored writes nothing, and its unit of work still runs, which saves its feed
        /// version, without a manifest entry.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_ABatchOfRecordsAllAlreadyStored_WritesNothing_AndSavesItsFeedVersion()
        {
            var harness = new Harness(stopAtWait: 2, enableBatchManifest: true, storedRowsModel: true);
            harness.Feeder.Add(100, BuildStatusData("a1", KnownDiagnosticGuid));
            harness.Awaiter.OnWait = wait =>
            {
                if (wait == 1)
                {
                    harness.Feeder.Add(200, BuildStatusData("a1", KnownDiagnosticGuid));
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
        /// A <see cref="StatusDataProcessor2"/> over stand-ins, built with its internal constructor on a fake clock
        /// (<see cref="Time"/>): a <see cref="VersionedFeedFeeder{T}"/>, a database cache of diagnostic Ids that resolves
        /// <see cref="DiagnosticIdsInDatabase"/> (at first, only the known diagnostic) and counts its forced refreshes, a rows
        /// persister that fails as told (<see cref="FailNextWrite"/>) and records each write otherwise, recording location and
        /// metadata persisters, a recording tracker of unknown diagnostic Ids, and a tracking record that holds the last feed
        /// version saved. A record's row id is the same each time it is mapped, as the real mapper's is. Commits always
        /// succeed. The device and diagnostic filterers keep every record, unless others are given. The run stops at the
        /// <c>stopAtWait</c>th wait between iterations. With <c>storedRowsModel</c>, the rows and location rows are written to
        /// a <see cref="StoredFeedRecordModel"/> as well, whose keys reject an id already stored and whose commits can fail
        /// after applying (<see cref="FailNextCommitAfterApplying"/>), and it is the processor's stored record reader;
        /// without it, a stored record lookup fails the iteration.
        /// </summary>
        sealed class Harness
        {
            readonly CancellationTokenSource stopping = new();
            readonly Queue<Exception> writeFailures = new();
            readonly Dictionary<string, long> rowIdsByGeotabId = new();
            readonly ModelTable<DbStatusData2, long> rowsTable;
            readonly ModelTable<DbStatusDataLocation2, long> locationsTable;
            readonly ModelTable<DbEntityMetadata2, long> metadataTable;
            long nextRowId = 1;

            public Harness(int stopAtWait, bool enableBatchManifest = false, Action<Mock<IAdapterConfiguration>> configure = null, Func<IAdapterConfiguration, IMinimumIntervalSampler<StatusData>> sampler = null,
                IGeotabDeviceFilterer deviceFilterer = null, IGeotabDiagnosticFilterer diagnosticFilterer = null, bool storedRowsModel = false)
            {
                if (storedRowsModel)
                {
                    Model = new StoredFeedRecordModel();
                    rowsTable = Model.AddTable<DbStatusData2, long>(row => row.id, () => RaiseDuplicateKey("PK_StatusData2"), StoredFeedRecordTable.StatusData2);
                    locationsTable = Model.AddTable<DbStatusDataLocation2, long>(location => location.id, () => RaiseDuplicateKey("PK_StatusDataLocations2"));
                    metadataTable = Model.AddTable<DbEntityMetadata2, long>(metadata => metadata.EntityId, null);
                }
                Awaiter = new CountingAwaiter<StatusDataProcessor2>(stopping, stopAtWait);
                DiagnosticIdsInDatabase[KnownDiagnosticGuid] = 1;

                var configuration = new Mock<IAdapterConfiguration>();
                configuration.Setup(adapterConfiguration => adapterConfiguration.StatusDataFeedIntervalSeconds).Returns(30);
                configuration.Setup(adapterConfiguration => adapterConfiguration.EnableStatusDataFeed).Returns(true);
                configuration.Setup(adapterConfiguration => adapterConfiguration.EnableBatchManifest).Returns(enableBatchManifest);
                configure?.Invoke(configuration);

                var diagnosticIdCache = new Mock<IGenericGeotabGUIDCacheableDbObjectCache2<DbDiagnosticId2, AdapterDatabaseUnitOfWorkContext>>();
                diagnosticIdCache.Setup(cache => cache.IsInitialized).Returns(true);
                diagnosticIdCache
                    .Setup(cache => cache.GetObjectIdByGeotabGUIDAsync(It.IsAny<Guid>()))
                    .Returns((Guid guid) => Task.FromResult(DiagnosticIdsInDatabase.TryGetValue(guid, out var id) ? id : (long?)null));
                diagnosticIdCache
                    .Setup(cache => cache.UpdateAsync(It.IsAny<bool>()))
                    .Returns((bool force) =>
                    {
                        if (force)
                        {
                            ForcedCacheRefreshes++;
                        }
                        return Task.CompletedTask;
                    });

                var rowsMapper = new Mock<IGeotabStatusDataDbStatusData2ObjectMapper>();
                rowsMapper
                    .Setup(mapper => mapper.CreateEntity(It.IsAny<StatusData>(), It.IsAny<long>(), It.IsAny<long>()))
                    .Returns((StatusData statusData, long deviceId, long diagnosticId) => new DbStatusData2
                    {
                        id = RowIdOf(statusData.Id.ToString()),
                        GeotabId = statusData.Id.ToString(),
                        Data = statusData.Data,
                        DateTime = statusData.DateTime.Value,
                        DeviceId = deviceId,
                        DiagnosticId = diagnosticId,
                        DatabaseWriteOperationType = Common.DatabaseWriteOperationType.Insert,
                        RecordCreationTimeUtc = DateTime.UtcNow
                    });
                var metadataMapper = new Mock<IDbStatusData2DbEntityMetadata2EntityMapper>();
                metadataMapper
                    .Setup(mapper => mapper.CreateEntities(It.IsAny<List<DbStatusData2>>()))
                    .Returns((List<DbStatusData2> rows) =>
                    {
                        MetadataMapperInputs.Add(rows.ConvertAll(row => row.GeotabId));
                        return rows.ConvertAll(row => new DbEntityMetadata2 { EntityId = row.id, DateTime = row.DateTime, DeviceId = row.DeviceId });
                    });

                var rowsPersister = new Mock<IGenericEntityPersister<DbStatusData2>>();
                rowsPersister
                    .Setup(persister => persister.PersistEntitiesToDatabaseAsync(It.IsAny<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>(),
                        It.IsAny<IEnumerable<DbStatusData2>>(), It.IsAny<CancellationTokenSource>(), It.IsAny<Logging.LogLevel>(), It.IsAny<bool>(), It.IsAny<bool>()))
                    .Returns((IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> _, IEnumerable<DbStatusData2> entities,
                        CancellationTokenSource _, Logging.LogLevel _, bool _, bool _) =>
                    {
                        if (writeFailures.TryDequeue(out var failure))
                        {
                            FailedWrites++;
                            throw failure;
                        }
                        rowsTable?.Write(entities);
                        var batch = entities.Select(entity => entity.GeotabId).ToList();
                        WrittenBatches.Add(batch);
                        WrittenEntities.AddRange(entities);
                        WrittenGeotabIds.AddRange(batch);
                        return Task.CompletedTask;
                    });
                var locationsPersister = new Mock<IGenericEntityPersister<DbStatusDataLocation2>>();
                locationsPersister
                    .Setup(persister => persister.PersistEntitiesToDatabaseAsync(It.IsAny<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>(),
                        It.IsAny<IEnumerable<DbStatusDataLocation2>>(), It.IsAny<CancellationTokenSource>(), It.IsAny<Logging.LogLevel>(), It.IsAny<bool>(), It.IsAny<bool>()))
                    .Returns((IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> _, IEnumerable<DbStatusDataLocation2> entities,
                        CancellationTokenSource _, Logging.LogLevel _, bool _, bool _) =>
                    {
                        locationsTable?.Write(entities);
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

                var tracker = new Mock<IServiceTracker<DbOServiceTracking2>>();
                tracker
                    .Setup(serviceTracker => serviceTracker.GetDbOServiceTrackingListAsync())
                    .ReturnsAsync(() => new List<DbOServiceTracking2>());
                tracker
                    .Setup(serviceTracker => serviceTracker.GetStatusDataService2InfoAsync())
                    .ReturnsAsync(() => new DbOServiceTracking2 { LastProcessedFeedVersion = SavedFeedVersions.LastOrDefault() });
                tracker
                    .Setup(serviceTracker => serviceTracker.UpdateDbOServiceTrackingRecordAsync(It.IsAny<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>(),
                        AdapterService.StatusDataProcessor2, It.IsAny<DateTime?>(), It.IsAny<long?>()))
                    .Returns((IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> _, AdapterService _, DateTime? _, long? lastProcessedFeedVersion) =>
                    {
                        SavedFeedVersions.Add(lastProcessedFeedVersion);
                        return Task.CompletedTask;
                    });

                var context = new Mock<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>();
                context
                    .Setup(unitOfWorkContext => unitOfWorkContext.CreateUnitOfWork(Databases.AdapterDatabase))
                    .Returns(() => Model?.CreateUnitOfWork() ?? new UnitOfWork(new FakeDbConnection("adapter", new List<string>()), 30));

                var recorder = new Mock<IGcapBatchManifestRecorder>(MockBehavior.Strict);
                recorder
                    .Setup(manifestRecorder => manifestRecorder.RecordInsertOnlyFeedBatchAsync(It.IsAny<IDatabaseUnitOfWorkContext>(), It.IsAny<GcapManifestEntry>(), It.IsAny<CancellationToken>()))
                    .Returns((IDatabaseUnitOfWorkContext _, GcapManifestEntry entry, CancellationToken _) =>
                    {
                        ManifestEntries.Add(entry);
                        return Task.CompletedTask;
                    });

                StateMachine.OnException = stopping.Cancel;
                Processor = new StatusDataProcessor2(configuration.Object, Mock.Of<IAdapterEnvironment<DbOServiceTracking2>>(environment => environment.AdapterVersion == new Version(5, 3, 0, 0) && environment.AdapterMachineName == "test-machine"), Awaiter, metadataMapper.Object,
                    Mock.Of<IExceptionHelper>(), metadataPersister.Object, rowsPersister.Object, locationsPersister.Object,
                    diagnosticIdCache.Object, deviceFilterer ?? new FixedDeviceFilterer(true), diagnosticFilterer ?? new KeepAllDiagnosticFilterer(), new GeotabIdConverter(Mock.Of<IExceptionHelper>()), Feeder,
                    rowsMapper.Object, sampler?.Invoke(configuration.Object) ?? new KeepAllSampler<StatusData>(), Mock.Of<IMyGeotabAPIHelper>(), tracker.Object, StateMachine, UnknownDiagnosticIdTracker,
                    context.Object, (IStoredFeedRecordIdReader)Model ?? new NoRecoveryExpectedReader(), recorder.Object, Mock.Of<IGcapWriterStatusReporter>(MockBehavior.Strict), Mock.Of<IAdapterStopTokens>(), Time);
            }

            /// <summary>
            /// The model of the tables, with <c>storedRowsModel</c>; otherwise <c>null</c>.
            /// </summary>
            public StoredFeedRecordModel Model { get; }

            /// <summary>
            /// The duplicate key errors the model raised, in order.
            /// </summary>
            public List<PostgresException> DuplicateKeyErrorsRaised { get; } = new();

            /// <summary>
            /// The GeotabIds of the rows each call of the metadata mapper was given, in order.
            /// </summary>
            public List<List<string>> MetadataMapperInputs { get; } = new();

            /// <summary>
            /// The rows the model has committed, in order.
            /// </summary>
            public IReadOnlyList<DbStatusData2> StoredRows => rowsTable.Committed;

            public List<string> StoredGeotabIds => StoredRows.Select(row => row.GeotabId).ToList();

            public List<long> StoredLocationIds => locationsTable.Committed.Select(location => location.id).ToList();

            public List<long> StoredMetadataEntityIds => metadataTable.Committed.Select(metadata => metadata.EntityId).ToList();

            /// <summary>
            /// The GeotabIds each stored record lookup asked for, sorted, one list per lookup.
            /// </summary>
            public string[][] ReaderCallGeotabIds => Model.ReaderCalls.Select(call => call.Select(id => rowIdsByGeotabId.Single(entry => entry.Value == (long)id).Key).Order().ToArray()).ToArray();

            public List<DbStatusData2> WrittenEntities { get; } = new();

            /// <summary>
            /// The row id of the record with <paramref name="geotabId"/>: the same each time it is mapped.
            /// </summary>
            public long RowIdOf(string geotabId) => rowIdsByGeotabId.TryGetValue(geotabId, out var id) ? id : rowIdsByGeotabId[geotabId] = nextRowId++;

            /// <summary>
            /// Has the model's next commit that runs apply its rows and then fail with <paramref name="failure"/>.
            /// </summary>
            public void FailNextCommitAfterApplying(Exception failure) => Model.FailNextCommitAfterApplying(failure);

            PostgresException RaiseDuplicateKey(string constraintName)
            {
                var duplicateKey = UniqueViolation(constraintName);
                DuplicateKeyErrorsRaised.Add(duplicateKey);
                return duplicateKey;
            }

            public CountingAwaiter<StatusDataProcessor2> Awaiter { get; }
            public Dictionary<Guid, long> DiagnosticIdsInDatabase { get; } = new();
            public int FailedWrites { get; private set; }
            public VersionedFeedFeeder<StatusData> Feeder { get; } = new() { AdapterServiceType = AdapterService.StatusDataProcessor2 };
            public int ForcedCacheRefreshes { get; private set; }
            public List<GcapManifestEntry> ManifestEntries { get; } = new();
            public StatusDataProcessor2 Processor { get; }
            public List<long?> SavedFeedVersions { get; } = new();
            public RecordingStateMachine StateMachine { get; } = new();
            public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 11, 9, 12, 0, 0, TimeSpan.Zero));
            public RecordingUnknownDiagnosticIdTracker UnknownDiagnosticIdTracker { get; } = new();
            public List<List<string>> WrittenBatches { get; } = new();
            public List<string> WrittenGeotabIds { get; } = new();

            /// <summary>
            /// Has the rows persister's next write fail with <paramref name="failure"/>, once.
            /// </summary>
            public void FailNextWrite(Exception failure) => writeFailures.Enqueue(failure);

            /// <summary>
            /// Ends the run, as the stopping token does.
            /// </summary>
            public void Stop() => stopping.Cancel();

            /// <summary>
            /// Runs the processor's loop directly, so that the test controls its stopping token. The loop is
            /// <see cref="Microsoft.Extensions.Hosting.BackgroundService"/>'s protected ExecuteAsync method.
            /// </summary>
            public Task RunAsync(CancellationToken testCancellationToken)
            {
                testCancellationToken.Register(stopping.Cancel);
                return (Task)typeof(StatusDataProcessor2)
                    .GetMethod("ExecuteAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(Processor, [stopping.Token])!;
            }
        }
    }
}
