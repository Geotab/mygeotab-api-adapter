using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Startup;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using NLog;
using System.Globalization;
using System.Text;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations
{
    /// <summary>
    /// Finishes a pending cycle at start-up step 10, from the step its disposition names, under the generation it was
    /// recorded with.
    /// </summary>
    public interface IPendingCycleFinisher
    {
        /// <summary>
        /// Finishes <paramref name="cycle"/> and returns the marker as it then stands.
        /// </summary>
        /// <param name="cycle">The cycle and its files.</param>
        /// <param name="disposition">The step it's finished from.</param>
        /// <param name="withoutEffects">A clear left it: its kept files are logged and its effects aren't applied.</param>
        /// <param name="marker">The marker as the checks read it.</param>
        /// <param name="cancellationToken">Cancels the work; redoing it is safe.</param>
        Task<MarkerRead> FinishAsync(PendingCycleRecord cycle, PendingCycleDisposition disposition, bool withoutEffects, MarkerRead marker, CancellationToken cancellationToken);
    }

    /// <summary>
    /// What start-up steps 9 to 11 decided, the marker as they left it, and the clear fingerprint they checked.
    /// </summary>
    /// <param name="Decision">The checks' decision.</param>
    /// <param name="Marker">The marker now; null only when there's none and no generation started.</param>
    /// <param name="ClearFingerprintUtc">The oldest <c>MyGeotabVersionInfo2</c> row's time as the checks read it: the
    /// value to record, since one read later could already follow a clear.</param>
    public sealed record GenerationStepResult(GenerationDecision Decision, MarkerRead? Marker, DateTime? ClearFingerprintUtc);

    /// <summary>
    /// Start-up steps 9 to 11: the checks; then the pending cycle finished or discarded; then a new generation started, a
    /// crashed start finished, or, publishing on, the marker's positions taken as the cursors of the streams it shows
    /// further on. A stop and ask refuses before anything is written. Every write is safe to repeat: a restart reads
    /// again and decides again.
    /// </summary>
    public sealed class GenerationStep
    {
        readonly Logger logger = LogManager.GetCurrentClassLogger();
        readonly GenerationCheckReader reader;
        readonly GenerationStarter starter;
        readonly IPendingCycleFinisher finisher;
        readonly IPublisherStateStore state;
        readonly ICycleFaults faults;
        readonly string source;
        readonly string? confirmationSetting;

        /// <summary>
        /// Initializes a new instance of the <see cref="GenerationStep"/> class.
        /// </summary>
        /// <param name="reader">Reads the checks' inputs.</param>
        /// <param name="starter">Starts and finishes generations.</param>
        /// <param name="finisher">Finishes a pending cycle.</param>
        /// <param name="state"><c>gcap</c>'s state.</param>
        /// <param name="faults">The crash tests' seam.</param>
        /// <param name="source">Today's <c>_publisher_source</c>.</param>
        /// <param name="confirmationSetting"><c>OverrideSettings:ConfirmNewGeneration</c>, or null.</param>
        public GenerationStep(GenerationCheckReader reader, GenerationStarter starter, IPendingCycleFinisher finisher, IPublisherStateStore state, ICycleFaults faults, string source, string? confirmationSetting)
        {
            this.reader = reader;
            this.starter = starter;
            this.finisher = finisher;
            this.state = state;
            this.faults = faults;
            this.source = source;
            this.confirmationSetting = confirmationSetting;
        }

        /// <summary>
        /// Runs the steps.
        /// </summary>
        /// <exception cref="StartupRefusedException">A stop and ask, the seam's precondition unmet, or a marker or
        /// <c>gcap</c> state that can't be read.</exception>
        public async Task<GenerationStepResult> RunAsync(CancellationToken cancellationToken)
        {
            var inputs = await reader.ReadAsync(source, confirmationSetting, cancellationToken);
            var decision = GenerationChecks.Evaluate(inputs);
            if (decision.Kind == GenerationDecisionKind.StopAndAsk)
            {
                throw new StartupRefusedException(RefusalMessage(decision, inputs));
            }
            LogDecision(decision, inputs);

            // Step 10. A cycle that confirmed findings concern waits for the new generation's reservation.
            var marker = inputs.Marker;
            var pendingCycle = decision.PendingCycle;
            if (pendingCycle.Disposition == PendingCycleDisposition.Discard)
            {
                logger.Error($"Discarding pending cycle {Number(pendingCycle.Cycle!.Cycle.CycleNumber)}: {pendingCycle.Reason}. These of its files may sit at the destination it was recorded for, in no publication log: {Files(pendingCycle.Cycle)}.");
                await state.DiscardPendingCycleAsync(pendingCycle.Cycle.Cycle.CycleNumber, cancellationToken);
                faults.Reached(FaultPoint.PendingCycleDiscarded);
            }
            else if (pendingCycle.WillFinish)
            {
                marker = await finisher.FinishAsync(pendingCycle.Cycle!, pendingCycle.Disposition, decision.PendingCycleWithoutEffects, marker!, cancellationToken);
            }

            // Step 11.
            switch (decision.Kind)
            {
                case GenerationDecisionKind.StartGeneration:
                    var discardAfterReservation = pendingCycle.Disposition == PendingCycleDisposition.Conflict ? pendingCycle.Cycle : null;
                    marker = await starter.StartAsync(new GenerationStart(decision.GenerationReason!, inputs.Instance, marker, inputs.OldestVersionRowUtc, discardAfterReservation), cancellationToken);
                    break;
                case GenerationDecisionKind.FinishPendingGeneration:
                    await starter.FinishAsync(inputs.Instance, marker!, inputs.OldestVersionRowUtc, cancellationToken);
                    break;
                default:
                    if (decision.ClearPendingGenerationIntent)
                    {
                        logger.Warn($"Clearing the intent of generation {Number(inputs.Instance.PendingGeneration!.Value)}, which the marker never received: its start was cut short before the reservation, and nothing calls for it now.");
                        await state.ClearPendingGenerationAsync(cancellationToken);
                        faults.Reached(FaultPoint.PendingGenerationCleared);
                    }
                    if (decision.AdoptedCursors.Count != 0)
                    {
                        logger.Warn($"The marker shows these streams published further than this database's cursors, and the database holds those entries, so the streams go on from the marker's positions: {string.Join(", ", decision.AdoptedCursors.Select(stream => $"{stream.TableName} at {Number(stream.LastConsumed.Id)}"))}.");
                        await state.ApplyEffectsAsync(new CycleEffects(decision.AdoptedCursors, []), cancellationToken);
                        faults.Reached(FaultPoint.CursorsAdopted);
                    }
                    break;
            }
            return new GenerationStepResult(decision, marker, inputs.OldestVersionRowUtc);
        }

        void LogDecision(GenerationDecision decision, GenerationCheckInputs inputs)
        {
            var marker = inputs.Marker?.Content;
            logger.Info(decision.Kind switch
            {
                GenerationDecisionKind.StartGeneration => $"The generation checks call for a new generation (reason '{decision.GenerationReason}'). {State(inputs)}",
                GenerationDecisionKind.FinishPendingGeneration => $"The generation checks found generation {Number(marker!.Generation)} reserved in the marker and its start unrecorded in gcap: finishing it. {State(inputs)}",
                _ => $"The generation checks passed: publishing on under generation {Number(marker!.Generation)} ({marker.GenerationToken}). {State(inputs)}",
            });
            if (decision.Confirmation == ConfirmationState.Confirmed)
            {
                logger.Warn($"OverrideSettings:ConfirmNewGeneration confirms a new generation over these findings: {string.Join(" ", decision.Findings.Select(finding => finding.Description))}");
            }
            else if (decision.Confirmation == ConfirmationState.Removable)
            {
                logger.Warn("OverrideSettings:ConfirmNewGeneration is set, but nothing needs confirming: it can be removed.");
            }
            if (decision.GcapBehindMarker)
            {
                logger.Warn($"The marker holds cycles this database never applied (log {Number(marker!.LogNumber)}, against {Number(inputs.Instance.LastAppliedLogNumber ?? 0)} applied): it was restored from a backup. Unfinished runs are registered again under new run numbers, so no published name is reused.");
            }
        }

        static string RefusalMessage(GenerationDecision decision, GenerationCheckInputs inputs)
        {
            var text = new StringBuilder("The Cloud Analytics Publisher stops and asks before publishing: publishing on here could reuse names the lake's consumers have seen, or leave rows out. It found:");
            foreach (var finding in decision.Findings)
            {
                text.Append(Environment.NewLine).Append("- ").Append(finding.Description);
            }
            text.Append(Environment.NewLine).Append(State(inputs));
            if (decision.Confirmation == ConfirmationState.ForAnotherSituation)
            {
                text.Append(Environment.NewLine).Append("OverrideSettings:ConfirmNewGeneration holds a code for another situation.");
            }
            text.Append(Environment.NewLine)
                .Append("If the settings point at the wrong adapter database or the wrong destination, correct them and restart. Otherwise, to start a new generation here, set OverrideSettings:ConfirmNewGeneration to ")
                .Append(decision.ConfirmationCode)
                .Append(" and restart the publisher.");
            return text.ToString();
        }

        static string State(GenerationCheckInputs inputs)
        {
            var instance = inputs.Instance;
            var marker = inputs.Marker?.Content;
            var text = new StringBuilder($"gcap: instance {instance.InstanceId:D}, destination {(instance.DestinationId is Guid destination ? destination.ToString("D") : "none")}, last applied log {(instance.LastAppliedLogNumber is long applied ? Number(applied) : "none")}");
            if (marker == null)
            {
                text.Append("; no marker at the destination.");
                return text.ToString();
            }
            text.Append($"; the marker: instance {marker.InstanceId:D}, destination {marker.DestinationId:D}, generation {Number(marker.Generation)} ({marker.GenerationToken}, reason '{marker.GenerationReason}'), log {Number(marker.LogNumber)}, version {Number(marker.Version)}.");
            var cursors = inputs.Progress.ToDictionary(row => row.TableName, row => row.LastConsumedId, StringComparer.Ordinal);
            if (marker.Streams.Count != 0)
            {
                text.Append(" Streams, cursor against the marker: ")
                    .Append(string.Join(", ", marker.Streams.OrderBy(entry => entry.Key, StringComparer.Ordinal).Select(entry => $"{entry.Key} {Number(cursors.GetValueOrDefault(entry.Key))}/{Number(entry.Value.LastConsumed.Id)}")))
                    .Append('.');
            }
            return text.ToString();
        }

        static string Files(PendingCycleRecord cycle) => cycle.Files.Count == 0
            ? "none"
            : string.Join(", ", cycle.Files.Select(file => $"{file.FilePath} ({(file.State == PendingFileState.Written ? "written" : "recorded")})"));

        static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);
    }
}
