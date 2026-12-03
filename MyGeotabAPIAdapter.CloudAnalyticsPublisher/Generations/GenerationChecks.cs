using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Startup;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using MyGeotabAPIAdapter.Database;
using System.Globalization;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations
{
    /// <summary>
    /// The start-up checks (start-up step 9): from <c>gcap</c>'s state, the marker and the few values they're compared
    /// with, one decision, taken before anything is written. Every finding is evaluated, so a refusal names them all, and
    /// a stop and ask prevails over a reset. Pure: the recorded-state tests call it directly.
    /// </summary>
    public static class GenerationChecks
    {
        /// <summary>The reason of the first generation published to a destination.</summary>
        public const string FirstPublishReason = "first publish";

        /// <summary>The reason of a generation that a clear's reset calls for.</summary>
        public const string ResetReason = "reset";

        /// <summary>The reason of a generation the operator confirmed.</summary>
        public const string ConfirmedReason = "confirmed";

        /// <summary>
        /// Decides from <paramref name="inputs"/>.
        /// </summary>
        /// <exception cref="StartupRefusedException"><c>gcap</c> holds more than one pending cycle, files of no cycle, or a
        /// cycle whose effects can't be read.</exception>
        public static GenerationDecision Evaluate(GenerationCheckInputs inputs)
        {
            ArgumentNullException.ThrowIfNull(inputs);
            var instance = inputs.Instance;
            var marker = inputs.Marker?.Content;
            var pendingCycle = ClassifyPendingCycle(instance, inputs.Pending, inputs.Marker);
            var carriesPendingGeneration = instance.PendingGeneration is long pendingGeneration && marker != null
                && marker.Generation == pendingGeneration && string.Equals(marker.GenerationToken, instance.PendingGenerationToken, StringComparison.Ordinal);
            var findings = new List<GenerationFinding>();

            if (marker == null)
            {
                if (instance.DestinationId is Guid recordedDestination)
                {
                    findings.Add(GenerationFindings.NoMarkerFinding(recordedDestination));
                }
            }
            else
            {
                // The marker against gcap. When the marker carries the pending generation, its destination id and log
                // number are the reservation's, which step 4 of the start then records.
                if (instance.DestinationId is not Guid recordedDestination)
                {
                    if (marker.InstanceId == instance.InstanceId && carriesPendingGeneration == false)
                    {
                        findings.Add(GenerationFindings.RestoredBeforeFirstPublishFinding(marker));
                    }
                }
                else if (carriesPendingGeneration == false && marker.DestinationId != recordedDestination)
                {
                    findings.Add(GenerationFindings.DestinationDiffersFinding(recordedDestination, marker));
                }
                if (marker.InstanceId != instance.InstanceId)
                {
                    findings.Add(GenerationFindings.InstanceDiffersFinding(instance.InstanceId, marker));
                }
                if (string.Equals(marker.Source, inputs.Source, StringComparison.Ordinal) == false)
                {
                    findings.Add(GenerationFindings.SourceDiffersFinding(marker, inputs.Source));
                }
                if (marker.AnnouncedCycleId != null && pendingCycle.Disposition != PendingCycleDisposition.FinishFromFiles)
                {
                    findings.Add(GenerationFindings.AnnouncedUnknownCycleFinding(marker));
                }
                if (carriesPendingGeneration == false && instance.LastAppliedLogNumber is long applied && marker.LogNumber < applied)
                {
                    findings.Add(GenerationFindings.MarkerBehindAppliedLogFinding(marker, applied));
                }
            }
            if (instance.ClearFingerprintUtc is DateTime recordedFingerprint && inputs.OldestVersionRowUtc != recordedFingerprint)
            {
                findings.Add(GenerationFindings.ClearFingerprintDiffersFinding(recordedFingerprint, inputs.OldestVersionRowUtc));
            }

            pendingCycle = WithProbedNames(pendingCycle, inputs.PendingFileStates);
            findings.AddRange(pendingCycle.Findings);

            // The stream and run checks run on the cursors as they'll stand once step 10 is done.
            var withEffects = pendingCycle.WillFinish && instance.ResetPending == false;
            var cursors = ProjectCursors(inputs.Progress, withEffects ? ReadEffects(pendingCycle.Cycle!.Cycle) : null);
            var adopted = new List<StreamEffect>();
            if (marker != null)
            {
                // After a reset every stream's marker position is ahead of its emptied cursor on purpose.
                if (instance.ResetPending == false)
                {
                    CheckStreams(marker, cursors, inputs.ManifestRows, findings, adopted);
                }
                CheckRunPositions(marker, cursors, inputs.ManifestRows, inputs.IssuedIdentity, findings);
            }

            var clearIntent = instance.PendingGeneration != null && carriesPendingGeneration == false;
            var settingSet = string.IsNullOrWhiteSpace(inputs.ConfirmationSetting) == false;
            if (findings.Count != 0)
            {
                var code = ConfirmationCode.Compute(findings, instance.InstanceId, marker);
                if (settingSet && ConfirmationCode.Matches(inputs.ConfirmationSetting, code))
                {
                    return Decide(GenerationDecisionKind.StartGeneration, ConfirmedReason, ConfirmationState.Confirmed);
                }
                return Decide(GenerationDecisionKind.StopAndAsk, null, settingSet ? ConfirmationState.ForAnotherSituation : ConfirmationState.NotSet);

                GenerationDecision Decide(GenerationDecisionKind kind, string? reason, ConfirmationState confirmation) =>
                    new(kind, reason, pendingCycle, instance.ResetPending, clearIntent, [], false, findings, code, confirmation);
            }

            var settingState = settingSet ? ConfirmationState.Removable : ConfirmationState.NotSet;
            if (carriesPendingGeneration)
            {
                return new(GenerationDecisionKind.FinishPendingGeneration, null, pendingCycle, instance.ResetPending, false, [], false, findings, null, settingState);
            }
            if (marker == null && instance.DestinationId == null)
            {
                return new(GenerationDecisionKind.StartGeneration, FirstPublishReason, pendingCycle, instance.ResetPending, clearIntent, [], false, findings, null, settingState);
            }
            if (instance.ResetPending)
            {
                return new(GenerationDecisionKind.StartGeneration, ResetReason, pendingCycle, true, clearIntent, [], false, findings, null, settingState);
            }
            // Once step 10 is done, a marker log above the one this database applied means cycles it never applied.
            var markerLog = pendingCycle.WillFinish ? pendingCycle.Cycle!.Cycle.LogNumber : marker!.LogNumber;
            var appliedLog = pendingCycle.WillFinish ? pendingCycle.Cycle!.Cycle.LogNumber : instance.LastAppliedLogNumber ?? 0;
            return new(GenerationDecisionKind.CarryOn, null, pendingCycle, false, clearIntent, adopted, markerLog > appliedLog, findings, null, settingState);
        }

        /// <summary>
        /// The pending cycle's disposition, tested in this order: its lineage, its staleness, then the marker's log number
        /// against its own.
        /// </summary>
        /// <exception cref="StartupRefusedException">More than one cycle is pending, or files belong to none.</exception>
        public static PendingCycleAssessment ClassifyPendingCycle(PublisherInstanceRow instance, PendingState pending, MarkerRead? marker)
        {
            ArgumentNullException.ThrowIfNull(instance);
            ArgumentNullException.ThrowIfNull(pending);
            if (pending.StrayFiles.Count != 0)
            {
                throw new StartupRefusedException($"gcap.PendingFile holds {Count(pending.StrayFiles.Count)} file(s) of no pending cycle ({string.Join(", ", pending.StrayFiles.Select(file => file.FilePath))}). The publisher writes a cycle and its files together, so the table was edited: restore gcap from a backup, or ask for help.");
            }
            if (pending.Cycles.Count > 1)
            {
                throw new StartupRefusedException($"gcap.PendingCycle holds {Count(pending.Cycles.Count)} cycles ({string.Join(", ", pending.Cycles.Select(record => Count(record.Cycle.CycleNumber)))}); the publisher keeps at most one, so the table was edited: restore gcap from a backup, or ask for help.");
            }
            if (pending.Cycles.Count == 0)
            {
                return PendingCycleAssessment.NoCycle;
            }

            var record = pending.Cycles[0];
            var cycle = record.Cycle;
            if (marker == null)
            {
                return Discarded("there's no marker at the destination now");
            }
            var content = marker.Content;
            if (instance.DestinationId != content.DestinationId)
            {
                return Discarded($"the marker's destination id {content.DestinationId:D} isn't the one gcap recorded");
            }
            if (content.Generation != cycle.Generation || string.Equals(content.GenerationToken, cycle.GenerationToken, StringComparison.Ordinal) == false)
            {
                return Discarded($"the marker is of generation {Count(content.Generation)} ({content.GenerationToken}), and the cycle was recorded under generation {Count(cycle.Generation)} ({cycle.GenerationToken})");
            }
            if (cycle.LogNumber < content.LogNumber)
            {
                return Discarded($"it's stale: its log number {Count(cycle.LogNumber)} is below the marker's {Count(content.LogNumber)}, so the database was restored from a backup taken while it was pending");
            }
            if (cycle.LogNumber == content.LogNumber)
            {
                return content.CycleId == cycle.CycleId
                    ? new(PendingCycleDisposition.FinishFromApply, record, null, [])
                    : Conflict(GenerationFindings.LogNumberTakenFinding(cycle, content));
            }
            if (cycle.LogNumber == content.LogNumber + 1)
            {
                if (content.AnnouncedCycleId == cycle.CycleId)
                {
                    return new(PendingCycleDisposition.FinishFromFiles, record, null, []);
                }
                if (content.AnnouncedCycleId != null)
                {
                    // Another cycle is announced: the marker-wide finding names it.
                    return new(PendingCycleDisposition.Conflict, record, null, []);
                }
                // Only the announcement writes the marker after step 1, so any other change is another writer's.
                return string.Equals(marker.StoreVersion, cycle.ExpectedMarkerVersion, StringComparison.Ordinal)
                    ? new(PendingCycleDisposition.FinishFromAnnouncement, record, null, [])
                    : Conflict(GenerationFindings.MarkerChangedUnderCycleFinding(cycle, marker.StoreVersion));
            }
            return Conflict(GenerationFindings.MarkerBehindPendingCycleFinding(cycle, content));

            PendingCycleAssessment Discarded(string reason) => new(PendingCycleDisposition.Discard, record, reason, []);

            PendingCycleAssessment Conflict(GenerationFinding finding) => new(PendingCycleDisposition.Conflict, record, null, [finding]);
        }

        static PendingCycleAssessment WithProbedNames(PendingCycleAssessment pendingCycle, IReadOnlyDictionary<string, DestinationFileState> states)
        {
            if (pendingCycle.NeedsProbe == false)
            {
                return pendingCycle;
            }
            var others = new List<GenerationFinding>();
            foreach (var file in pendingCycle.Cycle!.Files)
            {
                if (states.TryGetValue(file.FilePath, out var state) == false)
                {
                    throw new ArgumentException($"What the destination holds at {file.FilePath} wasn't read.", nameof(states));
                }
                if (state.Status == DestinationFileStatus.Complete && state.Holds(file.Checksums) == false)
                {
                    others.Add(GenerationFindings.NameHoldsOtherContentFinding(file, state));
                }
            }
            return others.Count == 0 ? pendingCycle : pendingCycle with { Disposition = PendingCycleDisposition.Conflict, Findings = [.. pendingCycle.Findings, .. others] };
        }

        static CycleEffects ReadEffects(PendingCycleRow cycle)
        {
            try
            {
                return CycleEffects.Parse(cycle.Effects);
            }
            catch (InvalidDataException exception)
            {
                throw new StartupRefusedException($"The effects of pending cycle {Count(cycle.CycleNumber)} can't be read: {exception.Message} gcap.PendingCycle was edited: restore gcap from a backup, or ask for help.", exception);
            }
        }

        static Dictionary<(string Table, string Service), long> ProjectCursors(IReadOnlyList<StreamProgressRow> progress, CycleEffects? effects)
        {
            var cursors = progress.ToDictionary(row => (row.TableName, row.ServiceId), row => row.LastConsumedId);
            foreach (var stream in effects?.Streams ?? [])
            {
                var key = (stream.TableName, stream.ServiceId);
                cursors[key] = Math.Max(cursors.GetValueOrDefault(key), stream.LastConsumed.Id);
            }
            return cursors;
        }

        static void CheckStreams(MarkerContent marker, Dictionary<(string Table, string Service), long> cursors, IReadOnlyDictionary<long, ManifestEntry> rows, List<GenerationFinding> findings, List<StreamEffect> adopted)
        {
            foreach (var (table, stream) in marker.Streams.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            {
                var cursor = cursors.GetValueOrDefault((table, stream.ServiceId));
                if (stream.LastConsumed.Id <= cursor)
                {
                    continue;
                }
                var found = rows.GetValueOrDefault(stream.LastConsumed.Id);
                // A match: the database holds everything the lake has from this stream, so the stream goes on from there.
                if (IsRow(found, table, stream.ServiceId, stream.LastConsumed))
                {
                    adopted.Add(new StreamEffect(table, stream.ServiceId, stream.LastConsumed));
                }
                else
                {
                    findings.Add(GenerationFindings.StreamAheadMismatchFinding(table, stream, cursor, found));
                }
            }
        }

        static void CheckRunPositions(MarkerContent marker, Dictionary<(string Table, string Service), long> cursors, IReadOnlyDictionary<long, ManifestEntry> rows, long? issuedIdentity, List<GenerationFinding> findings)
        {
            if (marker.MaxPosition is long maxPosition && (issuedIdentity is not long issued || issued < maxPosition))
            {
                findings.Add(GenerationFindings.MaxPositionNotIssuedFinding(maxPosition, issuedIdentity));
            }
            foreach (var (table, runs) in marker.Runs.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            {
                if (runs.MaxTag is not long tag || runs.MaxTagFingerprint == null)
                {
                    continue;
                }
                var stream = GcapStreamCatalog.Streams.First(candidate => string.Equals(candidate.TableName, table, StringComparison.Ordinal));
                var cursor = cursors.GetValueOrDefault((table, stream.ServiceId));
                // Only a row that's there and differs counts: the purge and the safety net delete rows.
                if (tag > cursor && rows.TryGetValue(tag, out var found) && IsRow(found, table, stream.ServiceId, runs.MaxTagFingerprint) == false)
                {
                    findings.Add(GenerationFindings.RunTagMismatchFinding(table, tag, cursor, runs.MaxTagFingerprint, found));
                }
            }
        }

        static bool IsRow(ManifestEntry? row, string table, string service, ManifestFingerprint fingerprint)
        {
            return row != null && string.Equals(row.TableName, table, StringComparison.Ordinal) && string.Equals(row.ServiceId, service, StringComparison.Ordinal) && row.Fingerprint == fingerprint;
        }

        static string Count(long value) => value.ToString(CultureInfo.InvariantCulture);
    }
}
