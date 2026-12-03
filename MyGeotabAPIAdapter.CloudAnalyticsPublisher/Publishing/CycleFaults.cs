namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing
{
    /// <summary>
    /// A point in the publisher's work after which a crash leaves state that a restart must recover: each comes right
    /// after a write to <c>gcap</c> or to the destination. The crash tests stop the publisher at every one, then start a
    /// fresh publisher on the same state.
    /// </summary>
    public enum FaultPoint
    {
        /// <summary>A generation's intent is recorded in <c>gcap</c>; the marker isn't reserved yet.</summary>
        GenerationIntentRecorded,

        /// <summary>The marker holds the new generation; <c>gcap</c> doesn't record it as started yet.</summary>
        GenerationReserved,

        /// <summary>After a reservation, a pending cycle that the confirmed findings concerned is discarded.</summary>
        GenerationPendingCycleDiscarded,

        /// <summary><c>gcap</c> records the generation as started.</summary>
        GenerationStartCompleted,

        /// <summary>A pending cycle of another lineage, or a stale one, is discarded.</summary>
        PendingCycleDiscarded,

        /// <summary>A generation's intent that the marker never received is cleared.</summary>
        PendingGenerationCleared,

        /// <summary>Streams take the marker's positions as their cursors.</summary>
        CursorsAdopted,

        /// <summary>Start-up step 12: the missing stream progress rows are inserted.</summary>
        StreamProgressEnsured,

        /// <summary>A cycle's files are built in the working directory; nothing is recorded yet.</summary>
        CycleBuilt,

        /// <summary>A cycle without files or events applied its effects, its steps 1 and 5 at once.</summary>
        CycleAppliedWithoutFiles,

        /// <summary>Step 1: the cycle and its files are recorded in <c>gcap</c>.</summary>
        CycleRecorded,

        /// <summary>The marker announces the cycle.</summary>
        CycleAnnounced,

        /// <summary>A recorded data file was built again, and its row updated.</summary>
        RebuiltFileRecorded,

        /// <summary>The destination holds a data file; its row still says recorded.</summary>
        DataFileUploaded,

        /// <summary>A data file's row says written.</summary>
        DataFileMarkedWritten,

        /// <summary>The log file was generated again, and its row updated.</summary>
        LogRegeneratedRecorded,

        /// <summary>The destination holds the log file; its row still says recorded.</summary>
        LogUploaded,

        /// <summary>The log file's row says written.</summary>
        LogMarkedWritten,

        /// <summary>Step 4: the marker carries the cycle.</summary>
        MarkerSwapped,

        /// <summary>Step 5: the cycle's effects are applied and its rows deleted.</summary>
        CycleApplied,

        /// <summary>Step 6: a chunk of consumed manifest rows is purged.</summary>
        PurgeChunkDeleted,

        /// <summary>A registration's run numbers are reserved in the marker.</summary>
        RunsReserved,

        /// <summary>A registration's runs are inserted.</summary>
        RunsRegistered,

        /// <summary>Start-up step 12: the tables whose switch changed are switched, with their runs.</summary>
        TablesSwitched,
    }

    /// <summary>
    /// The seam the crash tests use to stop the publisher at a <see cref="FaultPoint"/>. In production it does nothing.
    /// </summary>
    public interface ICycleFaults
    {
        /// <summary>
        /// Called once the write before <paramref name="point"/> has completed.
        /// </summary>
        void Reached(FaultPoint point);
    }

    /// <summary>
    /// The production <see cref="ICycleFaults"/>: no faults.
    /// </summary>
    public sealed class NoCycleFaults : ICycleFaults
    {
        /// <summary>The single instance.</summary>
        public static NoCycleFaults Instance { get; } = new();

        NoCycleFaults()
        {
        }

        /// <inheritdoc/>
        public void Reached(FaultPoint point)
        {
        }
    }
}
