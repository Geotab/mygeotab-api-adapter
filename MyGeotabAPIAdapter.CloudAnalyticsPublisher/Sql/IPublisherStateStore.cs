using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.Database;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql
{
    /// <summary>
    /// The publisher's own state in <c>gcap</c>: its instance row, the stream cursors, the published tables, the pending
    /// cycle and its files, the runs, and the adapter's writer statuses. Each method that writes is one transaction, so a crash leaves either all of it
    /// or none.
    /// </summary>
    public interface IPublisherStateStore
    {
        /// <summary>
        /// Reads the instance row.
        /// </summary>
        Task<PublisherInstanceRow> ReadInstanceAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Reads every stream's cursor.
        /// </summary>
        Task<IReadOnlyList<StreamProgressRow>> ReadStreamProgressAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Adds a cursor at 0 for each of these streams that has none; keeps the others as they are.
        /// </summary>
        Task EnsureStreamProgressAsync(IReadOnlyList<GcapStream> streams, CancellationToken cancellationToken);

        /// <summary>
        /// Reads every table's row in <c>gcap.PublishedTable</c>.
        /// </summary>
        Task<IReadOnlyList<PublishedTableRow>> ReadPublishedTablesAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Adds a row for each of these tables that has none, switched as given; keeps the others as they are.
        /// </summary>
        Task EnsurePublishedTablesAsync(IReadOnlyDictionary<string, bool> switches, CancellationToken cancellationToken);

        /// <summary>
        /// Reads every pending cycle with its files, and any file whose cycle has no row.
        /// </summary>
        Task<PendingState> ReadPendingAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Records a cycle and its files (the cycle's step 1).
        /// </summary>
        /// <returns>The files, with their ids.</returns>
        /// <exception cref="InvalidOperationException">A cycle is pending already.</exception>
        Task<IReadOnlyList<PendingFileRow>> RecordCycleAsync(PendingCycleRow cycle, IReadOnlyList<PendingFileRow> files, CancellationToken cancellationToken);

        /// <summary>
        /// Marks a pending file written.
        /// </summary>
        Task MarkFileWrittenAsync(long fileId, CancellationToken cancellationToken);

        /// <summary>
        /// Updates a recorded file built again: its rows, size, checksums and key range.
        /// </summary>
        Task UpdateRebuiltFileAsync(PendingFileRow file, CancellationToken cancellationToken);

        /// <summary>
        /// Applies a cycle (its step 5): its effects, its log number as the last applied, and the deletion of its pending
        /// rows.
        /// </summary>
        /// <returns>Whether it was pending; false if it had been applied already.</returns>
        /// <exception cref="InvalidOperationException">An effect would move a cursor or a run back, names a stream, table or
        /// run with no row, or names a run that's done or abandoned.</exception>
        Task<bool> CompleteCycleAsync(long cycleNumber, CycleEffects effects, long logNumber, CancellationToken cancellationToken);

        /// <summary>
        /// Applies effects with no cycle recorded: a cycle that publishes no file and records no event does its steps 1
        /// and 5 at once.
        /// </summary>
        /// <exception cref="InvalidOperationException">An effect would move a cursor or a run back, names a stream, table or
        /// run with no row, or names a run that's done or abandoned.</exception>
        Task ApplyEffectsAsync(CycleEffects effects, CancellationToken cancellationToken);

        /// <summary>
        /// Deletes a pending cycle and its files without applying it.
        /// </summary>
        Task DiscardPendingCycleAsync(long cycleNumber, CancellationToken cancellationToken);

        /// <summary>
        /// Records a generation's start as in progress, before the marker changes.
        /// </summary>
        Task RecordPendingGenerationAsync(long generation, string token, string reason, CancellationToken cancellationToken);

        /// <summary>
        /// Clears a generation's start that never reached the marker.
        /// </summary>
        Task ClearPendingGenerationAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Finishes a generation's start once the marker carries it: the destination, the source, the fingerprint, the
        /// marker's log number as the last applied, the reset and the pending generation cleared, every unfinished run
        /// abandoned, the first start's runs registered and the summaries they cover dropped, and each table's
        /// published-table row, where it has one, switched as the record sets it, a switched-on table's skipped key
        /// cleared.
        /// </summary>
        /// <exception cref="InvalidOperationException">The generation isn't the pending one.</exception>
        Task CompleteGenerationStartAsync(GenerationStartRecord start, CancellationToken cancellationToken);

        /// <summary>
        /// Records the clear fingerprint.
        /// </summary>
        Task RecordClearFingerprintAsync(DateTime? fingerprintUtc, CancellationToken cancellationToken);

        /// <summary>
        /// Reads the adapter's writer statuses.
        /// </summary>
        Task<IReadOnlyList<WriterStatusRow>> ReadWriterStatusesAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Reads every run registered or running, by table name (ordinal) and run number.
        /// </summary>
        Task<IReadOnlyList<ExportRunRow>> ReadUnfinishedRunsAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Reads each table's highest run number, whatever its run's state; a table with no run is absent.
        /// </summary>
        Task<IReadOnlyDictionary<string, int>> ReadLastRunNumbersAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Registers runs whose numbers the marker holds: each inserted registered, at its first chunk, with no rows
        /// written and nothing to resume after, its time from the database's clock.
        /// </summary>
        /// <exception cref="InvalidOperationException">A number isn't above every number its table has, so it may be
        /// published already; nothing is inserted.</exception>
        Task RegisterRunsAsync(IReadOnlyList<NewExportRun> runs, CancellationToken cancellationToken);

        /// <summary>
        /// Registers runs as the other overload does, and deletes the purge summaries <paramref name="consumedSummaryIds"/>
        /// names in the same transaction: those the runs repair, and those that need no repair.
        /// </summary>
        /// <exception cref="InvalidOperationException">A number isn't above every number its table has, or a summary is
        /// gone; nothing is inserted or deleted.</exception>
        Task RegisterRunsAsync(IReadOnlyList<NewExportRun> runs, IReadOnlyList<long> consumedSummaryIds, CancellationToken cancellationToken);

        /// <summary>
        /// Registers runs as the first overload does, and, in the same transaction, deletes the purge summaries and writer
        /// gaps <paramref name="consumption"/> names, changes the bounds of the open writer-gap repairs it names, lowers
        /// the skipped keys it names, each unless it's lower already, switches the tables it names: a switched-off
        /// table's runs abandoned and its skipped key lowered to the key they hadn't read, a switched-on table's key
        /// cleared, and each row's switch and its time set, the time from the database's clock; abandons the runs it
        /// replaces; and records the re-export request it names as the last registered.
        /// </summary>
        /// <exception cref="ArgumentException">A run is of a table the registration switches off.</exception>
        /// <exception cref="InvalidOperationException">A number isn't above every number its table has, a summary or a
        /// writer gap is gone, a repair isn't a registered writer-gap repair that's still open with its start no lower, a
        /// table has no published-table row, a switched-off table's run isn't unfinished or it has one the switch doesn't
        /// name, a switched row holds that switch already or, switched on, another skipped key, a replaced run isn't
        /// unfinished, or the re-export request is the last registered already; nothing is inserted, deleted or
        /// changed.</exception>
        Task RegisterRunsAsync(IReadOnlyList<NewExportRun> runs, RunConsumption consumption, CancellationToken cancellationToken);

        /// <summary>
        /// Reads every purge summary, in id order.
        /// </summary>
        Task<IReadOnlyList<PurgeSummaryRow>> ReadPurgeSummariesAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Reads every writer gap, in id order.
        /// </summary>
        Task<IReadOnlyList<WriterGapRow>> ReadWriterGapsAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Reads every writer-gap repair of <paramref name="generation"/>, whatever its state, by table and number.
        /// </summary>
        Task<IReadOnlyList<ExportRunRow>> ReadWriterGapRepairsAsync(long generation, CancellationToken cancellationToken);
    }
}
