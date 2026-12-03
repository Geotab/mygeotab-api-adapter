using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using MyGeotabAPIAdapter.Database;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The publisher's <c>gcap</c> state in memory, for the tests: each method is one transaction, applied whole or not at
    /// all, as the SQL store's are. <see cref="Before"/> runs before a method applies (a fault there changes nothing) and
    /// <see cref="After"/> once it has (a fault there is a lost response: the change stands). The contract tests run the
    /// same cases here and on both engines, so this state behaves as the database does.
    /// </summary>
    sealed class InMemoryPublisherState : IPublisherStateStore, IManifestStore
    {
        readonly object sync = new();
        readonly Dictionary<(string Table, string Service), long> progress = new();
        readonly SortedDictionary<long, PendingCycleRow> cycles = new();
        readonly SortedDictionary<long, PendingFileRow> files = new();
        readonly SortedDictionary<long, ManifestEntry> manifest = new();
        readonly Dictionary<string, PublishedTableState> publishedTables = new(StringComparer.Ordinal);
        readonly List<ExportRunRow> runs = new();
        readonly List<PurgeSummaryRow> purgeSummaries = new();
        readonly List<WriterStatusRow> writerStatuses = new();
        readonly List<WriterGapRow> writerGaps = new();
        long nextFileId = 1;
        long nextSummaryId;
        long nextWriterGapId;
        long? issuedIdentity;

        public InMemoryPublisherState(Guid? instanceId = null)
        {
            Instance = new PublisherInstanceRow(instanceId ?? Guid.NewGuid(), null, null, null, null, null, null, false, null, null, null);
        }

        /// <summary>
        /// Runs before a method applies, with the method's name; a test throws from it to fail the call cleanly.
        /// </summary>
        public Action<string> Before { get; set; }

        /// <summary>
        /// Runs once a method has applied, with its name; a test throws from it to lose the response.
        /// </summary>
        public Action<string> After { get; set; }

        /// <summary>
        /// The instance row, which a test may set as a scenario needs.
        /// </summary>
        public PublisherInstanceRow Instance { get; set; }

        /// <summary>
        /// The calls made, by method name, in order.
        /// </summary>
        public List<string> Calls { get; } = new();

        /// <summary>
        /// The database's clock, for the times the store records.
        /// </summary>
        public TimeProvider Clock { get; set; } = TimeProvider.System;

        DateTime Now => Clock.GetUtcNow().UtcDateTime;

        public sealed record PublishedTableState(string TableName, bool Enabled, DateTime? SkippedKeyMin, DateTime EnabledChangedUtc = default, DateTime? LastSnapshotStartedUtc = null);

        T Apply<T>(string name, Func<T> work)
        {
            lock (sync)
            {
                Calls.Add(name);
                Before?.Invoke(name);
                var result = work();
                After?.Invoke(name);
                return result;
            }
        }

        void Apply(string name, Action work) => Apply<bool>(name, () =>
        {
            work();
            return true;
        });

        // Seeding and inspection, for the tests.

        public long AddManifestEntry(ManifestEntry entry)
        {
            lock (sync)
            {
                var id = (issuedIdentity ?? 0) + 1;
                issuedIdentity = id;
                manifest.Add(id, entry with { Id = id });
                return id;
            }
        }

        /// <summary>
        /// Sets the identity's last issued value, as a database whose rows were purged would have it; the next entry
        /// added takes the value after it.
        /// </summary>
        public void SetIssuedIdentity(long? value)
        {
            lock (sync)
            {
                issuedIdentity = value;
            }
        }

        public IReadOnlyList<ManifestEntry> ManifestEntries
        {
            get
            {
                lock (sync)
                {
                    return manifest.Values.ToList();
                }
            }
        }

        /// <summary>
        /// What the reset that the adapter's clear script calls does to <c>gcap</c>: the manifest, the purge summaries, the
        /// cursors, the runs, the writer statuses and the writer gaps deleted, the manifest's identity left as it is; the
        /// clear fingerprint gone, the reset pending and its time set. The pending cycle, the published tables and the rest
        /// of the instance row stay.
        /// </summary>
        public void ResetForAdapterClear()
        {
            lock (sync)
            {
                manifest.Clear();
                purgeSummaries.Clear();
                progress.Clear();
                runs.Clear();
                writerStatuses.Clear();
                writerGaps.Clear();
                Instance = Instance with { ClearFingerprintUtc = null, ResetPending = true, LastResetUtc = Now };
            }
        }

        /// <summary>
        /// A copy of the whole state, as a backup of the database holds it, the identities included; <see cref="Restore"/>
        /// puts it back, as a restore of that backup does. The rows are records, so copying the collections copies them.
        /// </summary>
        public StateBackup Backup()
        {
            lock (sync)
            {
                return new StateBackup(new(progress), new(cycles), new(files), new(manifest), new(publishedTables, StringComparer.Ordinal), [.. runs], [.. purgeSummaries], [.. writerStatuses], [.. writerGaps], nextFileId, nextSummaryId, nextWriterGapId, issuedIdentity, Instance);
            }
        }

        /// <summary>
        /// Puts <paramref name="backup"/> back, whatever the state holds now.
        /// </summary>
        public void Restore(StateBackup backup)
        {
            lock (sync)
            {
                Refill(progress, backup.Progress);
                Refill(cycles, backup.Cycles);
                Refill(files, backup.Files);
                Refill(manifest, backup.Manifest);
                Refill(publishedTables, backup.PublishedTables);
                Refill(runs, backup.Runs);
                Refill(purgeSummaries, backup.PurgeSummaries);
                Refill(writerStatuses, backup.WriterStatuses);
                Refill(writerGaps, backup.WriterGaps);
                nextFileId = backup.NextFileId;
                nextSummaryId = backup.NextSummaryId;
                nextWriterGapId = backup.NextWriterGapId;
                issuedIdentity = backup.IssuedIdentity;
                Instance = backup.Instance;
            }
        }

        static void Refill<TKey, TValue>(IDictionary<TKey, TValue> target, IEnumerable<KeyValuePair<TKey, TValue>> saved)
        {
            target.Clear();
            foreach (var (key, value) in saved)
            {
                target.Add(key, value);
            }
        }

        static void Refill<T>(List<T> target, IEnumerable<T> saved)
        {
            target.Clear();
            target.AddRange(saved);
        }

        /// <summary>
        /// The state as <see cref="Backup"/> copied it.
        /// </summary>
        public sealed record StateBackup(
            Dictionary<(string Table, string Service), long> Progress,
            SortedDictionary<long, PendingCycleRow> Cycles,
            SortedDictionary<long, PendingFileRow> Files,
            SortedDictionary<long, ManifestEntry> Manifest,
            Dictionary<string, PublishedTableState> PublishedTables,
            List<ExportRunRow> Runs,
            List<PurgeSummaryRow> PurgeSummaries,
            List<WriterStatusRow> WriterStatuses,
            List<WriterGapRow> WriterGaps,
            long NextFileId,
            long NextSummaryId,
            long NextWriterGapId,
            long? IssuedIdentity,
            PublisherInstanceRow Instance);

        public void SetPublishedTable(string tableName, bool enabled, DateTime? skippedKeyMin = null, DateTime? lastSnapshotStartedUtc = null, DateTime? enabledChangedUtc = null)
        {
            lock (sync)
            {
                publishedTables[tableName] = new PublishedTableState(tableName, enabled, skippedKeyMin, enabledChangedUtc ?? Now, lastSnapshotStartedUtc);
            }
        }

        public PublishedTableState PublishedTable(string tableName)
        {
            lock (sync)
            {
                return publishedTables.TryGetValue(tableName, out var table) ? table : null;
            }
        }

        /// <summary>
        /// Adds a snapshot run in a state, as the database tests' fixture inserts one.
        /// </summary>
        public void AddExportRun(string tableName, int runNumber, short state)
        {
            AddExportRun(new ExportRunRow(tableName, runNumber, RunKind.Snapshot, "first publish", null, 20261022091500, runNumber, null, null, null, null, null, null, null, 1, 0, (RunState)state, Now, null));
        }

        public void AddExportRun(ExportRunRow run)
        {
            lock (sync)
            {
                runs.Add(run);
            }
        }

        /// <summary>
        /// Replaces the run with <paramref name="run"/>'s table and number, as an edit of the database would.
        /// </summary>
        public void ReplaceExportRun(ExportRunRow run)
        {
            lock (sync)
            {
                var index = runs.FindIndex(candidate => candidate.TableName == run.TableName && candidate.RunNumber == run.RunNumber);
                runs[index >= 0 ? index : throw new InvalidOperationException($"No run {run.RunNumber} of {run.TableName}.")] = run;
            }
        }

        // Each new run numbered above its table's last, and an export with its next period's start, as gcap checks them.
        void CheckNewRuns(IReadOnlyList<NewExportRun> newRuns)
        {
            var last = LastRunNumbers();
            foreach (var run in newRuns)
            {
                var table = run.Request.TableName;
                if (run.RunNumber <= last.GetValueOrDefault(table))
                {
                    throw new InvalidOperationException($"Run {run.RunNumber.ToString(CultureInfo.InvariantCulture)} of {table} can't be registered: gcap.ExportRun has run {last[table].ToString(CultureInfo.InvariantCulture)} of that table already, and run numbers only rise.");
                }
                if (run.Request.Kind == RunKind.Export && run.Request.NextPeriodStart == null)
                {
                    throw new InvalidOperationException("CK_ExportRun_NextPeriodStart: an export needs its next period's start.");
                }
                last[table] = run.RunNumber;
            }
        }

        void AddNewRuns(IReadOnlyList<NewExportRun> newRuns)
        {
            var registered = Now;
            foreach (var run in newRuns)
            {
                var request = run.Request;
                runs.Add(new ExportRunRow(request.TableName, run.RunNumber, request.Kind, request.Reason, request.RequestId, run.Generation, run.PositionTag, request.CutoffFrom,
                    request.KeyMin, request.KeyMax, request.StampMin, request.StampMax, request.NextPeriodStart, null, 1, 0, RunState.Registered, registered, null, request.GapDetail));
            }
        }

        /// <summary>
        /// A summary as the database tests' helper inserts one: two batches, 400 rows, an hour of stamps, and a day of keys
        /// from <paramref name="keyMin"/>, without key ranges.
        /// </summary>
        public void AddPurgeSummary(string tableName, string serviceId, long firstId, long lastId, DateTime? keyMin = null)
        {
            var stamp = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);
            AddPurgeSummary(new PurgeSummaryRow(0, tableName, serviceId, firstId, lastId, 2, 400, stamp, stamp.AddHours(1), keyMin, keyMin?.AddDays(1), null));
        }

        /// <summary>
        /// Adds <paramref name="summary"/> under the next id, which it returns.
        /// </summary>
        public long AddPurgeSummary(PurgeSummaryRow summary)
        {
            lock (sync)
            {
                var id = ++nextSummaryId;
                purgeSummaries.Add(summary with { Id = id });
                return id;
            }
        }

        public IReadOnlyList<(string Table, string Service, long FirstId, long LastId, DateTime? KeyMin)> PurgeSummaries
        {
            get
            {
                lock (sync)
                {
                    return purgeSummaries.Select(summary => (Table: summary.TableName, Service: summary.ServiceId, FirstId: summary.FirstManifestId, LastId: summary.LastManifestId, KeyMin: summary.KeyMin)).ToList();
                }
            }
        }

        public IReadOnlyList<PurgeSummaryRow> PurgeSummaryRows
        {
            get
            {
                lock (sync)
                {
                    return purgeSummaries.ToList();
                }
            }
        }

        public IReadOnlyList<ExportRunRow> ExportRuns
        {
            get
            {
                lock (sync)
                {
                    return runs.ToList();
                }
            }
        }

        public void AddWriterStatus(WriterStatusRow row)
        {
            lock (sync)
            {
                writerStatuses.Add(row);
            }
        }

        /// <summary>
        /// Replaces the writer status of <paramref name="row"/>'s service and machine, as the adapter's upsert does.
        /// </summary>
        public void SetWriterStatus(WriterStatusRow row)
        {
            lock (sync)
            {
                writerStatuses.RemoveAll(status => status.ServiceId == row.ServiceId && status.MachineName == row.MachineName);
                writerStatuses.Add(row);
            }
        }

        /// <summary>
        /// Sets the last tracking stamp of <paramref name="serviceId"/>'s writer status on <paramref name="machineName"/>,
        /// as an announced tracking write does.
        /// </summary>
        public void AnnounceTrackingWrite(string serviceId, string machineName, DateTime stamp)
        {
            lock (sync)
            {
                var index = writerStatuses.FindIndex(status => status.ServiceId == serviceId && status.MachineName == machineName);
                writerStatuses[index] = writerStatuses[index] with { LastTrackingUtc = stamp };
            }
        }

        /// <summary>
        /// Adds <paramref name="row"/> under the next id, which it returns, as a copy of the adapter starting with the
        /// switch on records one.
        /// </summary>
        public long AddWriterGap(WriterGapRow row)
        {
            lock (sync)
            {
                var id = ++nextWriterGapId;
                writerGaps.Add(row with { Id = id });
                return id;
            }
        }

        public IReadOnlyList<WriterGapRow> WriterGapRows
        {
            get
            {
                lock (sync)
                {
                    return writerGaps.ToList();
                }
            }
        }

        public IReadOnlyDictionary<(string Table, string Service), long> Progress
        {
            get
            {
                lock (sync)
                {
                    return new Dictionary<(string, string), long>(progress);
                }
            }
        }

        // IPublisherStateStore

        public Task<PublisherInstanceRow> ReadInstanceAsync(CancellationToken cancellationToken) => Task.FromResult(Apply(nameof(ReadInstanceAsync), () => Instance));

        public Task<IReadOnlyList<StreamProgressRow>> ReadStreamProgressAsync(CancellationToken cancellationToken)
        {
            return Task.FromResult<IReadOnlyList<StreamProgressRow>>(Apply(nameof(ReadStreamProgressAsync), () => progress.Select(entry => new StreamProgressRow(entry.Key.Table, entry.Key.Service, entry.Value)).ToList()));
        }

        public Task EnsureStreamProgressAsync(IReadOnlyList<GcapStream> streams, CancellationToken cancellationToken)
        {
            Apply(nameof(EnsureStreamProgressAsync), () =>
            {
                foreach (var stream in streams)
                {
                    progress.TryAdd((stream.TableName, stream.ServiceId), 0);
                }
            });
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<PublishedTableRow>> ReadPublishedTablesAsync(CancellationToken cancellationToken)
        {
            return Task.FromResult<IReadOnlyList<PublishedTableRow>>(Apply(nameof(ReadPublishedTablesAsync), () => publishedTables.Values
                .Select(table => new PublishedTableRow(table.TableName, table.Enabled, table.EnabledChangedUtc, table.SkippedKeyMin, table.LastSnapshotStartedUtc))
                .ToList()));
        }

        public Task EnsurePublishedTablesAsync(IReadOnlyDictionary<string, bool> switches, CancellationToken cancellationToken)
        {
            Apply(nameof(EnsurePublishedTablesAsync), () =>
            {
                foreach (var (tableName, enabled) in switches)
                {
                    publishedTables.TryAdd(tableName, new PublishedTableState(tableName, enabled, null, Now));
                }
            });
            return Task.CompletedTask;
        }

        public Task<PendingState> ReadPendingAsync(CancellationToken cancellationToken)
        {
            return Task.FromResult(Apply(nameof(ReadPendingAsync), () => new PendingState(
                cycles.Values.Select(cycle => new PendingCycleRecord(cycle, files.Values.Where(file => file.CycleNumber == cycle.CycleNumber).ToList())).ToList(),
                files.Values.Where(file => cycles.ContainsKey(file.CycleNumber) == false).ToList())));
        }

        public Task<IReadOnlyList<PendingFileRow>> RecordCycleAsync(PendingCycleRow cycle, IReadOnlyList<PendingFileRow> recordedFiles, CancellationToken cancellationToken)
        {
            return Task.FromResult<IReadOnlyList<PendingFileRow>>(Apply(nameof(RecordCycleAsync), () =>
            {
                if (cycles.Count != 0)
                {
                    throw new InvalidOperationException($"A cycle is pending already ({cycles.Count.ToString(CultureInfo.InvariantCulture)} in gcap.PendingCycle).");
                }
                if (recordedFiles.Any(file => file.CycleNumber != cycle.CycleNumber))
                {
                    throw new ArgumentException("Every file must belong to the cycle recorded.");
                }
                cycles.Add(cycle.CycleNumber, cycle);
                var recorded = new List<PendingFileRow>();
                foreach (var file in recordedFiles)
                {
                    var row = file with { Id = nextFileId++ };
                    files.Add(row.Id, row);
                    recorded.Add(row);
                }
                return recorded;
            }));
        }

        public Task MarkFileWrittenAsync(long fileId, CancellationToken cancellationToken)
        {
            Apply(nameof(MarkFileWrittenAsync), () =>
            {
                if (files.TryGetValue(fileId, out var file) == false)
                {
                    throw new InvalidOperationException($"Pending file {fileId.ToString(CultureInfo.InvariantCulture)} isn't recorded.");
                }
                files[fileId] = file with { State = PendingFileState.Written };
            });
            return Task.CompletedTask;
        }

        public Task UpdateRebuiltFileAsync(PendingFileRow file, CancellationToken cancellationToken)
        {
            Apply(nameof(UpdateRebuiltFileAsync), () =>
            {
                if (files.TryGetValue(file.Id, out var stored) == false)
                {
                    throw new InvalidOperationException($"Pending file {file.Id.ToString(CultureInfo.InvariantCulture)} isn't recorded.");
                }
                files[file.Id] = stored with
                {
                    RecordCount = file.RecordCount,
                    ByteSize = file.ByteSize,
                    Sha256 = file.Sha256,
                    Md5 = file.Md5,
                    KeyFrom = file.KeyFrom,
                    KeyTo = file.KeyTo,
                    State = PendingFileState.Recorded,
                };
            });
            return Task.CompletedTask;
        }

        public Task<bool> CompleteCycleAsync(long cycleNumber, CycleEffects effects, long logNumber, CancellationToken cancellationToken)
        {
            return Task.FromResult(Apply(nameof(CompleteCycleAsync), () =>
            {
                if (cycles.ContainsKey(cycleNumber) == false)
                {
                    return false;
                }
                ApplyEffects(effects);
                Instance = Instance with { LastAppliedLogNumber = logNumber };
                cycles.Remove(cycleNumber);
                foreach (var id in files.Values.Where(file => file.CycleNumber == cycleNumber).Select(file => file.Id).ToList())
                {
                    files.Remove(id);
                }
                return true;
            }));
        }

        public Task ApplyEffectsAsync(CycleEffects effects, CancellationToken cancellationToken)
        {
            Apply(nameof(ApplyEffectsAsync), () => ApplyEffects(effects));
            return Task.CompletedTask;
        }

        void ApplyEffects(CycleEffects effects)
        {
            effects.Validate();
            var runIndexes = new List<int>();
            foreach (var run in effects.Runs)
            {
                var index = runs.FindIndex(stored => stored.TableName == run.TableName && stored.RunNumber == run.RunNumber);
                if (index < 0 || TakesEffect(runs[index], run) == false)
                {
                    throw new InvalidOperationException($"Run {run.RunNumber.ToString(CultureInfo.InvariantCulture)} of {run.TableName} can't take this cycle's progress.");
                }
                runIndexes.Add(index);
            }
            // Checked whole before anything changes, as a rolled-back transaction leaves it.
            foreach (var stream in effects.Streams)
            {
                if (progress.TryGetValue((stream.TableName, stream.ServiceId), out var cursor) == false || cursor > stream.LastConsumed.Id)
                {
                    throw new InvalidOperationException($"The cursor of stream {stream.TableName}/{stream.ServiceId} can't move to {stream.LastConsumed.Id.ToString(CultureInfo.InvariantCulture)}.");
                }
            }
            foreach (var table in effects.Tables)
            {
                if (publishedTables.ContainsKey(table.TableName) == false)
                {
                    throw new InvalidOperationException($"Table {table.TableName} has no row in gcap.PublishedTable.");
                }
            }
            foreach (var run in effects.Runs.Where(run => run.SnapshotStartedUtc != null))
            {
                if (publishedTables.ContainsKey(run.TableName) == false)
                {
                    throw new InvalidOperationException($"Table {run.TableName} has no row in gcap.PublishedTable.");
                }
            }
            foreach (var stream in effects.Streams)
            {
                progress[(stream.TableName, stream.ServiceId)] = stream.LastConsumed.Id;
            }
            foreach (var table in effects.Tables)
            {
                var stored = publishedTables[table.TableName];
                publishedTables[table.TableName] = stored with { SkippedKeyMin = stored.SkippedKeyMin is DateTime skipped && skipped <= table.SkippedKeyMin ? skipped : table.SkippedKeyMin };
            }
            for (var effect = 0; effect < effects.Runs.Count; effect++)
            {
                var run = effects.Runs[effect];
                var index = runIndexes[effect];
                runs[index] = runs[index] with
                {
                    State = run.State,
                    ResumeAfter = run.ResumeAfter,
                    NextChunkNumber = run.NextChunkNumber,
                    NextPeriodStart = run.NextPeriodStart,
                    RecordsWritten = run.RecordsWritten,
                    PositionTag = run.PositionTag,
                    CompletedUtc = run.State == RunState.Done ? Now : null,
                };
                if (run.SnapshotStartedUtc is DateTime started)
                {
                    var stored = publishedTables[run.TableName];
                    publishedTables[run.TableName] = stored with { LastSnapshotStartedUtc = stored.LastSnapshotStartedUtc is DateTime last && last >= started ? last : started };
                }
            }
        }

        // The SQL store's conditions: an unfinished run, moving forward, under its own tag or a writer-gap repair's first.
        static bool TakesEffect(ExportRunRow stored, RunEffect run)
        {
            return stored.State is RunState.Registered or RunState.Running
                && stored.NextChunkNumber <= run.NextChunkNumber
                && stored.RecordsWritten <= run.RecordsWritten
                && (stored.NextPeriodStart == null || (run.NextPeriodStart is DateTime next && stored.NextPeriodStart <= next))
                && (stored.PositionTag == run.PositionTag || (stored.PositionTag == 0 && stored.Reason == RunReasons.WriterGap));
        }

        public Task DiscardPendingCycleAsync(long cycleNumber, CancellationToken cancellationToken)
        {
            Apply(nameof(DiscardPendingCycleAsync), () =>
            {
                cycles.Remove(cycleNumber);
                foreach (var id in files.Values.Where(file => file.CycleNumber == cycleNumber).Select(file => file.Id).ToList())
                {
                    files.Remove(id);
                }
            });
            return Task.CompletedTask;
        }

        public Task RecordPendingGenerationAsync(long generation, string token, string reason, CancellationToken cancellationToken)
        {
            Apply(nameof(RecordPendingGenerationAsync), () => Instance = Instance with { PendingGeneration = generation, PendingGenerationToken = token, PendingGenerationReason = reason });
            return Task.CompletedTask;
        }

        public Task ClearPendingGenerationAsync(CancellationToken cancellationToken)
        {
            Apply(nameof(ClearPendingGenerationAsync), () => Instance = Instance with { PendingGeneration = null, PendingGenerationToken = null, PendingGenerationReason = null });
            return Task.CompletedTask;
        }

        public Task CompleteGenerationStartAsync(GenerationStartRecord start, CancellationToken cancellationToken)
        {
            Apply(nameof(CompleteGenerationStartAsync), () =>
            {
                if (Instance.PendingGeneration != start.Generation)
                {
                    throw new InvalidOperationException($"Generation {start.Generation.ToString(CultureInfo.InvariantCulture)} isn't the one gcap.PublisherInstance has pending.");
                }
                // Checked whole before anything changes, as a rolled-back transaction leaves it.
                CheckNewRuns(start.Runs);
                if (start.SkippedKeys.FirstOrDefault(key => publishedTables.ContainsKey(key.TableName) == false) is { } missing)
                {
                    throw new InvalidOperationException($"Table {missing.TableName} has no row in gcap.PublishedTable, so the generation's start, which lowers its skipped key, isn't recorded.");
                }
                Instance = Instance with
                {
                    DestinationId = start.DestinationId,
                    SourceName = start.SourceName,
                    ClearFingerprintUtc = start.ClearFingerprintUtc,
                    LastAppliedLogNumber = start.LastAppliedLogNumber,
                    ResetPending = false,
                    PendingGeneration = null,
                    PendingGenerationToken = null,
                    PendingGenerationReason = null,
                };
                for (var index = 0; index < runs.Count; index++)
                {
                    if (runs[index].State is RunState.Registered or RunState.Running)
                    {
                        runs[index] = runs[index] with { State = RunState.Abandoned, CompletedUtc = Now };
                    }
                }
                AddNewRuns(start.Runs);
                foreach (var cover in start.Covers)
                {
                    purgeSummaries.RemoveAll(summary => summary.TableName == cover.TableName && summary.ServiceId == cover.ServiceId && (cover.KeyFrom == null || summary.KeyMin == null || summary.KeyMin >= cover.KeyFrom));
                }
                foreach (var (tableName, enabled) in start.Switches)
                {
                    if (publishedTables.TryGetValue(tableName, out var row))
                    {
                        publishedTables[tableName] = row with
                        {
                            Enabled = enabled,
                            EnabledChangedUtc = row.Enabled == enabled ? row.EnabledChangedUtc : Now,
                            SkippedKeyMin = enabled ? null : row.SkippedKeyMin,
                        };
                    }
                }
                foreach (var key in start.SkippedKeys)
                {
                    var stored = publishedTables[key.TableName];
                    publishedTables[key.TableName] = stored with { SkippedKeyMin = stored.SkippedKeyMin is DateTime skipped && skipped <= key.SkippedKeyMin ? skipped : key.SkippedKeyMin };
                }
            });
            return Task.CompletedTask;
        }

        public Task RecordClearFingerprintAsync(DateTime? fingerprintUtc, CancellationToken cancellationToken)
        {
            Apply(nameof(RecordClearFingerprintAsync), () => Instance = Instance with { ClearFingerprintUtc = fingerprintUtc });
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<WriterStatusRow>> ReadWriterStatusesAsync(CancellationToken cancellationToken)
        {
            return Task.FromResult<IReadOnlyList<WriterStatusRow>>(Apply(nameof(ReadWriterStatusesAsync), () => writerStatuses.ToList()));
        }

        public Task<IReadOnlyList<ExportRunRow>> ReadUnfinishedRunsAsync(CancellationToken cancellationToken)
        {
            return Task.FromResult<IReadOnlyList<ExportRunRow>>(Apply(nameof(ReadUnfinishedRunsAsync), () => runs
                .Where(run => run.State is RunState.Registered or RunState.Running)
                .OrderBy(run => run.TableName, StringComparer.Ordinal)
                .ThenBy(run => run.RunNumber)
                .ToList()));
        }

        public Task<IReadOnlyDictionary<string, int>> ReadLastRunNumbersAsync(CancellationToken cancellationToken)
        {
            return Task.FromResult<IReadOnlyDictionary<string, int>>(Apply(nameof(ReadLastRunNumbersAsync), () => LastRunNumbers()));
        }

        Dictionary<string, int> LastRunNumbers() => runs.GroupBy(run => run.TableName, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Max(run => run.RunNumber), StringComparer.Ordinal);

        public Task RegisterRunsAsync(IReadOnlyList<NewExportRun> newRuns, CancellationToken cancellationToken) => RegisterRunsAsync(newRuns, [], cancellationToken);

        public Task RegisterRunsAsync(IReadOnlyList<NewExportRun> newRuns, IReadOnlyList<long> consumedSummaryIds, CancellationToken cancellationToken) =>
            RegisterRunsAsync(newRuns, new RunConsumption(consumedSummaryIds, [], []), cancellationToken);

        public Task RegisterRunsAsync(IReadOnlyList<NewExportRun> newRuns, RunConsumption consumption, CancellationToken cancellationToken)
        {
            consumption.Validate();
            if (newRuns.Count == 0 && consumption.IsEmpty)
            {
                return Task.CompletedTask;
            }
            if (consumption.SwitchedOff.FirstOrDefault(off => newRuns.Any(run => run.Request.TableName == off.TableName)) is { } refused)
            {
                throw new ArgumentException($"A registration can't insert a run of {refused.TableName} and switch it off.", nameof(newRuns));
            }
            Apply(nameof(RegisterRunsAsync), () =>
            {
                // Checked whole before anything changes, as a rolled-back transaction leaves it.
                CheckNewRuns(newRuns);
                foreach (var id in consumption.SummaryIds)
                {
                    if (purgeSummaries.All(summary => summary.Id != id))
                    {
                        throw new InvalidOperationException($"Purge summary {id.ToString(CultureInfo.InvariantCulture)} is gone from gcap.PurgeSummary, so nothing that consumes it is registered.");
                    }
                }
                foreach (var id in consumption.WriterGapIds)
                {
                    if (writerGaps.All(gap => gap.Id != id))
                    {
                        throw new InvalidOperationException($"Writer gap {id.ToString(CultureInfo.InvariantCulture)} is gone from gcap.WriterGap, so nothing that consumes it is registered.");
                    }
                }
                var changed = consumption.BoundsChanges.Select(change => (Change: change, Index: runs.FindIndex(run => run.TableName == change.TableName && run.RunNumber == change.RunNumber))).ToList();
                foreach (var (change, index) in changed)
                {
                    if (index < 0 || TakesBounds(runs[index], change) == false)
                    {
                        throw new InvalidOperationException($"Run {change.RunNumber.ToString(CultureInfo.InvariantCulture)} of {change.TableName} can't take new bounds: it has no row in gcap.ExportRun, it isn't a writer-gap repair that's registered and still open, or the new bounds would raise its start or give it keys it hasn't.");
                    }
                }
                foreach (var key in consumption.SkippedKeys)
                {
                    if (publishedTables.ContainsKey(key.TableName) == false)
                    {
                        throw new InvalidOperationException($"Table {key.TableName} has no row in gcap.PublishedTable, so nothing that lowers its skipped key is registered.");
                    }
                }
                foreach (var off in consumption.SwitchedOff)
                {
                    foreach (var number in off.AbandonedRunNumbers)
                    {
                        if (runs.Any(run => run.TableName == off.TableName && run.RunNumber == number && run.State is RunState.Registered or RunState.Running) == false)
                        {
                            throw new InvalidOperationException($"Run {number.ToString(CultureInfo.InvariantCulture)} of {off.TableName} isn't unfinished any more, so nothing that switches its table off is registered.");
                        }
                    }
                    if (runs.Any(run => run.TableName == off.TableName && run.State is RunState.Registered or RunState.Running && off.AbandonedRunNumbers.Contains(run.RunNumber) == false))
                    {
                        throw new InvalidOperationException($"{off.TableName} has an unfinished run that its switch doesn't abandon, so nothing that switches it off is registered.");
                    }
                    if (publishedTables.TryGetValue(off.TableName, out var row) == false || row.Enabled == false)
                    {
                        throw new InvalidOperationException($"Table {off.TableName} has no row in gcap.PublishedTable, or it's switched off already, so nothing that switches it off is registered.");
                    }
                }
                foreach (var on in consumption.SwitchedOn)
                {
                    if (publishedTables.TryGetValue(on.TableName, out var row) == false || row.Enabled || row.SkippedKeyMin != on.SkippedKeyMin)
                    {
                        throw new InvalidOperationException($"Table {on.TableName} has no row in gcap.PublishedTable, it's switched on already, or its skipped key isn't the one read, so nothing that switches it on is registered.");
                    }
                }
                foreach (var replaced in consumption.Replaced)
                {
                    if (runs.Any(run => run.TableName == replaced.TableName && run.RunNumber == replaced.RunNumber && run.State is RunState.Registered or RunState.Running) == false)
                    {
                        throw new InvalidOperationException($"Run {replaced.RunNumber.ToString(CultureInfo.InvariantCulture)} of {replaced.TableName} isn't unfinished any more, so nothing that replaces it is registered.");
                    }
                }
                if (consumption.ReexportRequestId is string requestId && Instance.LastReexportRequestId == requestId)
                {
                    throw new InvalidOperationException($"Re-export request '{requestId}' is registered already, so nothing is registered again.");
                }
                AddNewRuns(newRuns);
                for (var index = 0; index < runs.Count; index++)
                {
                    if (consumption.Replaced.Contains(new RunKey(runs[index].TableName, runs[index].RunNumber)))
                    {
                        runs[index] = runs[index] with { State = RunState.Abandoned, CompletedUtc = Now };
                    }
                }
                purgeSummaries.RemoveAll(summary => consumption.SummaryIds.Contains(summary.Id));
                writerGaps.RemoveAll(gap => consumption.WriterGapIds.Contains(gap.Id));
                writerStatuses.RemoveAll(status => consumption.RemovedStatuses.Contains(new WriterStatusKey(status.ServiceId, status.MachineName, status.HeartbeatUtc)));
                foreach (var (change, index) in changed)
                {
                    runs[index] = runs[index] with { StampMin = change.StampMin, KeyMin = change.KeyMin, StampMax = change.StampMax, KeyMax = change.KeyMax, GapDetail = change.GapDetail };
                }
                foreach (var key in consumption.SkippedKeys)
                {
                    var stored = publishedTables[key.TableName];
                    publishedTables[key.TableName] = stored with { SkippedKeyMin = stored.SkippedKeyMin is DateTime skipped && skipped <= key.SkippedKeyMin ? skipped : key.SkippedKeyMin };
                }
                foreach (var off in consumption.SwitchedOff)
                {
                    for (var index = 0; index < runs.Count; index++)
                    {
                        if (runs[index].TableName == off.TableName && off.AbandonedRunNumbers.Contains(runs[index].RunNumber))
                        {
                            runs[index] = runs[index] with { State = RunState.Abandoned, CompletedUtc = Now };
                        }
                    }
                    var stored = publishedTables[off.TableName];
                    var key = off.KeyNotRead is DateTime notRead && (stored.SkippedKeyMin == null || stored.SkippedKeyMin > notRead) ? notRead : stored.SkippedKeyMin;
                    publishedTables[off.TableName] = stored with { Enabled = false, EnabledChangedUtc = Now, SkippedKeyMin = key };
                }
                foreach (var on in consumption.SwitchedOn)
                {
                    publishedTables[on.TableName] = publishedTables[on.TableName] with { Enabled = true, EnabledChangedUtc = Now, SkippedKeyMin = null };
                }
                if (consumption.ReexportRequestId != null)
                {
                    Instance = Instance with { LastReexportRequestId = consumption.ReexportRequestId };
                }
            });
            return Task.CompletedTask;
        }

        // The SQL store's conditions: a writer-gap repair, registered and still open, whose start and keys only lower.
        static bool TakesBounds(ExportRunRow stored, RepairBoundsChange change)
        {
            return stored.Kind == RunKind.Repair
                && stored.Reason == RunReasons.WriterGap
                && stored.State == RunState.Registered
                && stored.PositionTag == 0
                && stored.StampMax == null
                && stored.StampMin >= change.StampMin
                && ((stored.KeyMin == null && change.KeyMin == null) || stored.KeyMin >= change.KeyMin);
        }

        public Task<IReadOnlyList<PurgeSummaryRow>> ReadPurgeSummariesAsync(CancellationToken cancellationToken)
        {
            return Task.FromResult<IReadOnlyList<PurgeSummaryRow>>(Apply(nameof(ReadPurgeSummariesAsync), () => purgeSummaries.OrderBy(summary => summary.Id).ToList()));
        }

        public Task<IReadOnlyList<WriterGapRow>> ReadWriterGapsAsync(CancellationToken cancellationToken)
        {
            return Task.FromResult<IReadOnlyList<WriterGapRow>>(Apply(nameof(ReadWriterGapsAsync), () => writerGaps.OrderBy(gap => gap.Id).ToList()));
        }

        public Task<IReadOnlyList<ExportRunRow>> ReadWriterGapRepairsAsync(long generation, CancellationToken cancellationToken)
        {
            return Task.FromResult<IReadOnlyList<ExportRunRow>>(Apply(nameof(ReadWriterGapRepairsAsync), () => runs
                .Where(run => run.Kind == RunKind.Repair && run.Reason == RunReasons.WriterGap && run.Generation == generation)
                .OrderBy(run => run.TableName, StringComparer.Ordinal)
                .ThenBy(run => run.RunNumber)
                .ToList()));
        }

        // IManifestStore

        public Task<IReadOnlyList<ManifestEntry>> ReadPageAsync(string tableName, string serviceId, long afterId, int limit, CancellationToken cancellationToken)
        {
            return Task.FromResult<IReadOnlyList<ManifestEntry>>(Apply(nameof(ReadPageAsync), () => manifest.Values
                .Where(entry => entry.TableName == tableName && entry.ServiceId == serviceId && entry.Id > afterId)
                .Take(limit)
                .ToList()));
        }

        public Task<ManifestEntry> ReadEntryAsync(long id, CancellationToken cancellationToken)
        {
            return Task.FromResult(Apply(nameof(ReadEntryAsync), () => manifest.TryGetValue(id, out var entry) ? entry : null));
        }

        public Task<long?> ReadHighestIdAsync(string tableName, string serviceId, CancellationToken cancellationToken)
        {
            return Task.FromResult(Apply(nameof(ReadHighestIdAsync), () => manifest.Values.Where(entry => entry.TableName == tableName && entry.ServiceId == serviceId).Select(entry => (long?)entry.Id).Max()));
        }

        public Task<long?> ReadHighestPurgedIdAsync(string tableName, string serviceId, CancellationToken cancellationToken)
        {
            return Task.FromResult(Apply(nameof(ReadHighestPurgedIdAsync), () => purgeSummaries.Where(summary => summary.TableName == tableName && summary.ServiceId == serviceId).Select(summary => (long?)summary.LastManifestId).Max()));
        }

        public Task<long?> ReadIssuedIdentityAsync(CancellationToken cancellationToken) => Task.FromResult(Apply(nameof(ReadIssuedIdentityAsync), () => issuedIdentity));

        public Task<int> PurgeConsumedAsync(string tableName, string serviceId, long throughId, int maxRows, CancellationToken cancellationToken)
        {
            return Task.FromResult(Apply(nameof(PurgeConsumedAsync), () =>
            {
                var doomed = manifest.Values.Where(entry => entry.TableName == tableName && entry.ServiceId == serviceId && entry.Id <= throughId).Take(maxRows).Select(entry => entry.Id).ToList();
                doomed.ForEach(id => manifest.Remove(id));
                return doomed.Count;
            }));
        }
    }
}
