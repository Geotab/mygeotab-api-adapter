using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations
{
    /// <summary>
    /// What the start-up checks read: <c>gcap</c>'s state, the destination's marker, and the few adapter and manifest
    /// values the checks compare with it.
    /// </summary>
    /// <param name="Instance"><c>gcap.PublisherInstance</c>.</param>
    /// <param name="Pending">The pending cycles and their files.</param>
    /// <param name="Progress">The stream cursors; a stream without a row is at 0.</param>
    /// <param name="Marker">The marker, or null when the destination has none.</param>
    /// <param name="ManifestRows">The manifest rows that the marker's streams and run tags name, by id; a row that's gone
    /// is absent.</param>
    /// <param name="IssuedIdentity">The manifest identity's last issued value, or null before the first.</param>
    /// <param name="OldestVersionRowUtc">The oldest <c>MyGeotabVersionInfo2</c> row's time, or null when there's none.</param>
    /// <param name="Source">Today's <c>_publisher_source</c>.</param>
    /// <param name="ConfirmationSetting"><c>OverrideSettings:ConfirmNewGeneration</c>, or null.</param>
    /// <param name="PendingFileStates">What the destination holds under each name of a pending cycle that will be
    /// finished from its files or its announcement, by path; empty otherwise.</param>
    public sealed record GenerationCheckInputs(
        PublisherInstanceRow Instance,
        PendingState Pending,
        IReadOnlyList<StreamProgressRow> Progress,
        MarkerRead? Marker,
        IReadOnlyDictionary<long, ManifestEntry> ManifestRows,
        long? IssuedIdentity,
        DateTime? OldestVersionRowUtc,
        string Source,
        string? ConfirmationSetting,
        IReadOnlyDictionary<string, DestinationFileState> PendingFileStates);

    /// <summary>
    /// A stop-and-ask finding.
    /// </summary>
    /// <param name="Kind">The check that found it, as the confirmation code's text names it.</param>
    /// <param name="Values">What it compared, in canonical form: only values the adapter can't change while the operator
    /// reads the refusal, so the code stays the same until something here does.</param>
    /// <param name="Description">The sentence for the log, with whatever else helps.</param>
    public sealed record GenerationFinding(string Kind, string Values, string Description)
    {
        /// <summary>The finding's line in the confirmation code's text.</summary>
        public string CodeLine => $"{Kind}:{Values}";
    }

    /// <summary>
    /// What becomes of a pending cycle at start-up step 10.
    /// </summary>
    public enum PendingCycleDisposition
    {
        /// <summary>No cycle is pending.</summary>
        None,

        /// <summary>Of another lineage, or stale: discarded, with an error naming its files.</summary>
        Discard,

        /// <summary>The marker holds its swap: finished from step 5.</summary>
        FinishFromApply,

        /// <summary>The marker announces it: finished from step 2, its files.</summary>
        FinishFromFiles,

        /// <summary>Not announced yet, the marker as step 1 found it: finished from its announcement.</summary>
        FinishFromAnnouncement,

        /// <summary>Findings concern it: a stop and ask. Once confirmed, it's discarded after the new generation's
        /// reservation.</summary>
        Conflict,
    }

    /// <summary>
    /// The pending cycle's disposition, and the findings that concern it.
    /// </summary>
    /// <param name="Disposition">What becomes of it.</param>
    /// <param name="Cycle">The cycle and its files; null when none is pending.</param>
    /// <param name="Reason">Why it's discarded, for the error naming its files; null otherwise.</param>
    /// <param name="Findings">The findings that concern it.</param>
    public sealed record PendingCycleAssessment(PendingCycleDisposition Disposition, PendingCycleRecord? Cycle, string? Reason, IReadOnlyList<GenerationFinding> Findings)
    {
        /// <summary>No cycle is pending.</summary>
        public static PendingCycleAssessment NoCycle { get; } = new(PendingCycleDisposition.None, null, null, []);

        /// <summary>Whether it'll be finished from its files or its announcement, so what its names hold is read first.</summary>
        public bool NeedsProbe => Disposition is PendingCycleDisposition.FinishFromFiles or PendingCycleDisposition.FinishFromAnnouncement;

        /// <summary>Whether it'll be finished.</summary>
        public bool WillFinish => NeedsProbe || Disposition == PendingCycleDisposition.FinishFromApply;
    }

    /// <summary>
    /// What the start-up checks decided.
    /// </summary>
    public enum GenerationDecisionKind
    {
        /// <summary>Publish on under the marker's generation.</summary>
        CarryOn,

        /// <summary>The marker holds a generation whose start <c>gcap</c> hasn't recorded: finish it.</summary>
        FinishPendingGeneration,

        /// <summary>Start a new generation.</summary>
        StartGeneration,

        /// <summary>Refuse to start, with the findings and a confirmation code.</summary>
        StopAndAsk,
    }

    /// <summary>
    /// How <c>OverrideSettings:ConfirmNewGeneration</c> stood against the findings.
    /// </summary>
    public enum ConfirmationState
    {
        /// <summary>It isn't set.</summary>
        NotSet,

        /// <summary>It holds the findings' code: they're confirmed.</summary>
        Confirmed,

        /// <summary>It holds a code for another situation.</summary>
        ForAnotherSituation,

        /// <summary>It's set, and nothing needs confirming: it can be removed.</summary>
        Removable,
    }

    /// <summary>
    /// The start-up checks' decision: one outcome, the pending cycle's disposition, and what the preparation writes.
    /// </summary>
    /// <param name="Kind">The outcome.</param>
    /// <param name="GenerationReason">A new generation's reason (<c>first publish</c>, <c>reset</c> or <c>confirmed</c>);
    /// null otherwise.</param>
    /// <param name="PendingCycle">The pending cycle's disposition.</param>
    /// <param name="PendingCycleWithoutEffects">Whether a pending cycle is finished without applying its effects: a clear
    /// left it, and the reset emptied what they'd update.</param>
    /// <param name="ClearPendingGenerationIntent">Whether a generation's intent that the marker never received is
    /// cleared.</param>
    /// <param name="AdoptedCursors">The streams that take the marker's position as their cursor.</param>
    /// <param name="GcapBehindMarker">Whether, once the pending cycle is done, the marker holds cycles this database never
    /// applied: it was restored, and its unfinished runs are registered again under new numbers.</param>
    /// <param name="Findings">Every stop-and-ask finding.</param>
    /// <param name="ConfirmationCode">The findings' code; null without findings.</param>
    /// <param name="Confirmation">How the setting stood.</param>
    public sealed record GenerationDecision(
        GenerationDecisionKind Kind,
        string? GenerationReason,
        PendingCycleAssessment PendingCycle,
        bool PendingCycleWithoutEffects,
        bool ClearPendingGenerationIntent,
        IReadOnlyList<StreamEffect> AdoptedCursors,
        bool GcapBehindMarker,
        IReadOnlyList<GenerationFinding> Findings,
        string? ConfirmationCode,
        ConfirmationState Confirmation);
}
