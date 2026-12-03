using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Startup;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using MyGeotabAPIAdapter.Database;
using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The start-up checks on recorded states: each finding, every finding reported together, a stop and ask over a reset,
    /// a pending generation the marker carries or doesn't, each disposition of a pending cycle, what its names hold, the
    /// stream check and its adopted cursors, the run-position checks on projected cursors, and the confirmation code.
    /// </summary>
    public sealed class GenerationChecksTests
    {
        // The sample marker's ids, so gcap below is the database that wrote it.
        static readonly Guid InstanceId = Guid.Parse("0f8e7d6c-5b4a-4392-8170-6f5e4d3c2b1a");
        static readonly Guid DestinationId = Guid.Parse("6b1f9c2e-4a7d-4e1b-9c3a-0d2e8f7a6b5c");
        static readonly Guid PendingCycleId = Guid.Parse("c3d4e5f6-a7b8-4293-8415-c6d7e8f9a0b1");
        const string Source = "demo_fleet";
        const string StoreVersion = "\"etag-57\"";
        static readonly DateTime Fingerprint = new(2026, 1, 5, 10, 30, 0, DateTimeKind.Utc);

        static MarkerContent Marker() => MarkerContentTests.Sample() with { AnnouncedCycleId = null, AnnouncedLogNumber = null };

        static PublisherInstanceRow Gcap() => new(InstanceId, DestinationId, Source, Fingerprint, null, null, null, false, null, null, 41);

        // Between cycles: gcap applied the marker's last cycle (log 41), and the cursors are the marker's positions.
        static GenerationCheckInputs BetweenCycles() => new(
            Gcap(),
            new PendingState([], []),
            [new("LogRecords2", "LogRecordProcessor2", 811), new("StatusData2", "StatusDataProcessor2", 812)],
            new MarkerRead(Marker(), StoreVersion),
            new Dictionary<long, ManifestEntry>(),
            900,
            Fingerprint,
            Source,
            null,
            new Dictionary<string, DestinationFileState>());

        static GenerationCheckInputs WithMarker(GenerationCheckInputs inputs, MarkerContent marker, string storeVersion = StoreVersion) => inputs with { Marker = new MarkerRead(marker, storeVersion) };

        static GenerationCheckInputs WithCursor(GenerationCheckInputs inputs, string table, long cursor) => inputs with
        {
            Progress = inputs.Progress.Select(row => row.TableName == table ? row with { LastConsumedId = cursor } : row).ToList(),
        };

        static GenerationCheckInputs WithRows(GenerationCheckInputs inputs, params ManifestEntry[] rows) => inputs with { ManifestRows = rows.ToDictionary(row => row.Id) };

        static ManifestEntry Row(ManifestFingerprint fingerprint, string table = "LogRecords2", string service = "LogRecordProcessor2")
        {
            return new ManifestEntry(fingerprint.Id, table, service, GcapManifestEntry.BatchEntryKind, null, fingerprint.RecordCount, fingerprint.StampMin, fingerprint.StampMax, null, null, null, null, GcapLocatorKind.None, null, fingerprint.StampMax);
        }

        static PendingFileRow DataFile(string path, long size = 4096, char digit = 'a') => new(
            7, 41, PendingFileRole.Data, path, "LogRecords2", OutputKind.Stream, "LogRecordProcessor2", 812, 830, null, null, null, null, null, "{}",
            100, size, new string(digit, 64), new string(digit, 32), PendingFileState.Recorded);

        static readonly ManifestFingerprint EffectFingerprint = new(830, new DateTime(2026, 10, 22, 9, 20, 0, DateTimeKind.Utc), new DateTime(2026, 10, 22, 9, 21, 0, DateTimeKind.Utc), 500);

        static PendingCycleRecord Cycle(long logNumber = 42, long? generation = null, string token = null, string expected = StoreVersion, params PendingFileRow[] files)
        {
            var effects = new CycleEffects([new StreamEffect("LogRecords2", "LogRecordProcessor2", EffectFingerprint)], []).ToJson();
            var marker = Marker();
            return new PendingCycleRecord(new PendingCycleRow(41, PendingCycleId, logNumber, generation ?? marker.Generation, token ?? marker.GenerationToken, expected, effects, "[]"), files);
        }

        static GenerationCheckInputs WithCycle(GenerationCheckInputs inputs, PendingCycleRecord cycle, params (string Path, DestinationFileState State)[] probes) => inputs with
        {
            Pending = new PendingState([cycle], []),
            PendingFileStates = probes.ToDictionary(probe => probe.Path, probe => probe.State),
        };

        static string[] Kinds(GenerationDecision decision) => decision.Findings.Select(finding => finding.Kind).ToArray();

        [Fact]
        public void BetweenCycles_CarriesOn_WithNothingToWrite()
        {
            var decision = GenerationChecks.Evaluate(BetweenCycles());
            Assert.Equal(GenerationDecisionKind.CarryOn, decision.Kind);
            Assert.Empty(decision.Findings);
            Assert.Null(decision.ConfirmationCode);
            Assert.Equal(ConfirmationState.NotSet, decision.Confirmation);
            Assert.Equal(PendingCycleDisposition.None, decision.PendingCycle.Disposition);
            Assert.Empty(decision.AdoptedCursors);
            Assert.False(decision.ClearPendingGenerationIntent);
            Assert.False(decision.GcapBehindMarker);
        }

        [Fact]
        public void TheFirstPublish_StartsTheFirstGeneration()
        {
            var inputs = BetweenCycles() with
            {
                Instance = new PublisherInstanceRow(InstanceId, null, null, null, null, null, null, false, null, null, null),
                Marker = null,
                Progress = [],
            };
            var decision = GenerationChecks.Evaluate(inputs);
            Assert.Equal(GenerationDecisionKind.StartGeneration, decision.Kind);
            Assert.Equal(GenerationChecks.FirstPublishReason, decision.GenerationReason);
            Assert.Empty(decision.Findings);
        }

        [Fact]
        public void NoMarker_ButADestinationInGcap_StopsAndAsks()
        {
            var decision = GenerationChecks.Evaluate(BetweenCycles() with { Marker = null });
            Assert.Equal(GenerationDecisionKind.StopAndAsk, decision.Kind);
            Assert.Equal([GenerationFindings.NoMarker], Kinds(decision));
            Assert.Equal(ConfirmationCode.Length, decision.ConfirmationCode.Length);
            Assert.Contains("new or wiped destination", decision.Findings[0].Description);
        }

        [Fact]
        public void AMarkerOfThisDatabase_ThatGcapHasNoDestinationFor_StopsAndAsks_UnlessItCarriesThePendingGeneration()
        {
            var restored = BetweenCycles() with { Instance = Gcap() with { DestinationId = null, LastAppliedLogNumber = null } };
            Assert.Equal([GenerationFindings.RestoredBeforeFirstPublish], Kinds(GenerationChecks.Evaluate(restored)));

            var marker = Marker();
            var crashed = restored with { Instance = restored.Instance with { PendingGeneration = marker.Generation, PendingGenerationToken = marker.GenerationToken, PendingGenerationReason = "first publish" } };
            var decision = GenerationChecks.Evaluate(crashed);
            Assert.Equal(GenerationDecisionKind.FinishPendingGeneration, decision.Kind);
            Assert.Empty(decision.Findings);
            Assert.False(decision.ClearPendingGenerationIntent);
        }

        [Theory]
        [InlineData("destination", GenerationFindings.DestinationDiffers)]
        [InlineData("instance", GenerationFindings.InstanceDiffers)]
        [InlineData("source", GenerationFindings.SourceDiffers)]
        [InlineData("fingerprint", GenerationFindings.ClearFingerprintDiffers)]
        [InlineData("fingerprint gone", GenerationFindings.ClearFingerprintDiffers)]
        [InlineData("announced", GenerationFindings.AnnouncedUnknownCycle)]
        [InlineData("log behind", GenerationFindings.MarkerBehindAppliedLog)]
        public void EachFinding_StopsAndAsks(string change, string kind)
        {
            var inputs = BetweenCycles();
            inputs = change switch
            {
                "destination" => WithMarker(inputs, Marker() with { DestinationId = Guid.NewGuid() }),
                "instance" => WithMarker(inputs, Marker() with { InstanceId = Guid.NewGuid() }),
                "source" => inputs with { Source = "another_fleet" },
                "fingerprint" => inputs with { OldestVersionRowUtc = Fingerprint.AddDays(1) },
                "fingerprint gone" => inputs with { OldestVersionRowUtc = null },
                "announced" => WithMarker(inputs, Marker() with { AnnouncedCycleId = Guid.NewGuid(), AnnouncedLogNumber = 42 }),
                "log behind" => inputs with { Instance = inputs.Instance with { LastAppliedLogNumber = 45 } },
                _ => throw new ArgumentOutOfRangeException(nameof(change)),
            };
            var decision = GenerationChecks.Evaluate(inputs);
            Assert.Equal(GenerationDecisionKind.StopAndAsk, decision.Kind);
            Assert.Equal([kind], Kinds(decision));
        }

        [Fact]
        public void NoFingerprintRecorded_IsNoFinding()
        {
            var inputs = BetweenCycles() with { Instance = Gcap() with { ClearFingerprintUtc = null }, OldestVersionRowUtc = Fingerprint.AddDays(3) };
            Assert.Equal(GenerationDecisionKind.CarryOn, GenerationChecks.Evaluate(inputs).Kind);
        }

        [Fact]
        public void EveryFinding_IsReportedTogether()
        {
            var inputs = WithMarker(BetweenCycles(), Marker() with { DestinationId = Guid.NewGuid() }) with { Source = "another_fleet", OldestVersionRowUtc = null };
            var decision = GenerationChecks.Evaluate(inputs);
            Assert.Equal(
                [GenerationFindings.ClearFingerprintDiffers, GenerationFindings.DestinationDiffers, GenerationFindings.SourceDiffers],
                Kinds(decision).Order(StringComparer.Ordinal));
        }

        [Fact]
        public void AReset_StartsAGeneration_UnlessAFindingStopsAndAsks()
        {
            // The reset emptied the progress and the fingerprint: every stream's marker position is ahead on purpose.
            var reset = BetweenCycles() with
            {
                Instance = Gcap() with { ResetPending = true, ClearFingerprintUtc = null },
                Progress = [],
                OldestVersionRowUtc = Fingerprint.AddDays(30),
            };
            var decision = GenerationChecks.Evaluate(reset);
            Assert.Equal(GenerationDecisionKind.StartGeneration, decision.Kind);
            Assert.Equal(GenerationChecks.ResetReason, decision.GenerationReason);
            Assert.Empty(decision.Findings);

            // A clear followed by repointing the adapter at another MyGeotab database.
            var repointed = GenerationChecks.Evaluate(reset with { Source = "another_fleet" });
            Assert.Equal(GenerationDecisionKind.StopAndAsk, repointed.Kind);
            Assert.Equal([GenerationFindings.SourceDiffers], Kinds(repointed));
        }

        [Fact]
        public void APendingGenerationTheMarkerCarries_IsFinished_WhateverDestinationAndLogItReserved()
        {
            // A confirmed new destination: the reservation created a marker with its own destination id and log 0, and
            // gcap still holds the old destination and its log number.
            var marker = Marker() with { DestinationId = Guid.NewGuid(), LogNumber = 0, CycleNumber = 0, CycleId = null, Streams = new Dictionary<string, MarkerStream>(), Runs = new Dictionary<string, MarkerRuns>(), MaxPosition = null, Generation = 20261022120000, GenerationToken = "aaaabbbbcccc", GenerationReason = "confirmed" };
            var inputs = WithMarker(BetweenCycles(), marker) with
            {
                Instance = Gcap() with { PendingGeneration = 20261022120000, PendingGenerationToken = "aaaabbbbcccc", PendingGenerationReason = "confirmed" },
            };
            var decision = GenerationChecks.Evaluate(inputs);
            Assert.Equal(GenerationDecisionKind.FinishPendingGeneration, decision.Kind);
            Assert.Empty(decision.Findings);
        }

        [Fact]
        public void APendingGenerationTheMarkerDoesntCarry_IsCleared_AndTheRestDecideAfresh()
        {
            var inputs = BetweenCycles() with { Instance = Gcap() with { PendingGeneration = 20261022120000, PendingGenerationToken = "aaaabbbbcccc", PendingGenerationReason = "confirmed" } };
            var decision = GenerationChecks.Evaluate(inputs);
            Assert.Equal(GenerationDecisionKind.CarryOn, decision.Kind);
            Assert.True(decision.ClearPendingGenerationIntent);

            // The same token under another number isn't the reservation either.
            var marker = Marker();
            var other = inputs with { Instance = inputs.Instance with { PendingGeneration = marker.Generation + 1, PendingGenerationToken = marker.GenerationToken } };
            Assert.True(GenerationChecks.Evaluate(other).ClearPendingGenerationIntent);
        }

        [Fact]
        public void APendingCycleOfAnotherLineage_OrAStaleOne_IsDiscarded()
        {
            var marker = Marker();
            var otherGeneration = GenerationChecks.Evaluate(WithCycle(BetweenCycles(), Cycle(generation: marker.Generation - 1)));
            Assert.Equal(PendingCycleDisposition.Discard, otherGeneration.PendingCycle.Disposition);
            Assert.Contains("recorded under generation", otherGeneration.PendingCycle.Reason);
            Assert.Equal(GenerationDecisionKind.CarryOn, otherGeneration.Kind);

            var otherToken = GenerationChecks.Evaluate(WithCycle(BetweenCycles(), Cycle(token: "000000000000")));
            Assert.Equal(PendingCycleDisposition.Discard, otherToken.PendingCycle.Disposition);

            var noMarker = GenerationChecks.Evaluate(WithCycle(BetweenCycles(), Cycle()) with { Marker = null });
            Assert.Equal(PendingCycleDisposition.Discard, noMarker.PendingCycle.Disposition);
            Assert.Equal([GenerationFindings.NoMarker], Kinds(noMarker));

            // Restored from a backup taken mid-cycle: the marker applied log 41 long ago, after this cycle (40).
            var stale = GenerationChecks.Evaluate(WithCycle(BetweenCycles() with { Instance = Gcap() with { LastAppliedLogNumber = 39 } }, Cycle(logNumber: 40)));
            Assert.Equal(PendingCycleDisposition.Discard, stale.PendingCycle.Disposition);
            Assert.Contains("stale", stale.PendingCycle.Reason);
            Assert.True(stale.GcapBehindMarker);
        }

        [Fact]
        public void APendingCycle_IsFinishedFromTheStepTheMarkerShows()
        {
            var marker = Marker();
            var applied = GenerationChecks.Evaluate(WithCycle(WithMarker(BetweenCycles(), marker with { CycleId = PendingCycleId }), Cycle(logNumber: 41)));
            Assert.Equal(PendingCycleDisposition.FinishFromApply, applied.PendingCycle.Disposition);
            Assert.Equal(GenerationDecisionKind.CarryOn, applied.Kind);
            Assert.False(applied.GcapBehindMarker);

            var path = "LogRecords2/2026-10-22/a.parquet";
            var announced = GenerationChecks.Evaluate(WithCycle(WithMarker(BetweenCycles(), marker with { AnnouncedCycleId = PendingCycleId, AnnouncedLogNumber = 42 }), Cycle(files: DataFile(path)), (path, DestinationFileState.Absent)));
            Assert.Equal(PendingCycleDisposition.FinishFromFiles, announced.PendingCycle.Disposition);
            Assert.Empty(announced.Findings);

            var recorded = GenerationChecks.Evaluate(WithCycle(BetweenCycles(), Cycle(files: DataFile(path)), (path, DestinationFileState.Absent)));
            Assert.Equal(PendingCycleDisposition.FinishFromAnnouncement, recorded.PendingCycle.Disposition);
            Assert.False(recorded.GcapBehindMarker);
        }

        [Theory]
        [InlineData("log taken", GenerationFindings.LogNumberTaken)]
        [InlineData("marker changed", GenerationFindings.MarkerChangedUnderCycle)]
        [InlineData("another announced", GenerationFindings.AnnouncedUnknownCycle)]
        [InlineData("marker behind", GenerationFindings.MarkerBehindPendingCycle)]
        public void APendingCycleTheMarkerContradicts_IsAConflict_ThatStopsAndAsks(string change, string kind)
        {
            var inputs = change switch
            {
                "log taken" => WithCycle(BetweenCycles(), Cycle(logNumber: 41)),
                "marker changed" => WithCycle(BetweenCycles(), Cycle(expected: "\"etag-56\"")),
                "another announced" => WithCycle(WithMarker(BetweenCycles(), Marker() with { AnnouncedCycleId = Guid.NewGuid(), AnnouncedLogNumber = 42 }), Cycle()),
                "marker behind" => WithCycle(BetweenCycles(), Cycle(logNumber: 44)),
                _ => throw new ArgumentOutOfRangeException(nameof(change)),
            };
            var decision = GenerationChecks.Evaluate(inputs);
            Assert.Equal(PendingCycleDisposition.Conflict, decision.PendingCycle.Disposition);
            Assert.Equal(GenerationDecisionKind.StopAndAsk, decision.Kind);
            Assert.Equal([kind], Kinds(decision));
        }

        [Fact]
        public void APendingCyclesNames_HoldingOtherContent_StopAndAsk()
        {
            var ours = DataFile("LogRecords2/2026-10-22/a.parquet");
            var other = DataFile("LogRecords2/2026-10-22/b.parquet");
            var noChecksum = DataFile("LogRecords2/2026-10-22/c.parquet");
            var states = new[]
            {
                (ours.FilePath, DestinationFileState.Complete(new StoredChecksum(ChecksumAlgorithm.Sha256, ours.Sha256), ours.ByteSize)),
                (other.FilePath, DestinationFileState.Complete(new StoredChecksum(ChecksumAlgorithm.Sha256, new string('b', 64)), other.ByteSize)),
                (noChecksum.FilePath, DestinationFileState.Complete(null, noChecksum.ByteSize)),
            };
            var decision = GenerationChecks.Evaluate(WithCycle(BetweenCycles(), Cycle(files: [ours, other, noChecksum]), states));
            Assert.Equal(PendingCycleDisposition.Conflict, decision.PendingCycle.Disposition);
            Assert.Equal([GenerationFindings.NameHoldsOtherContent, GenerationFindings.NameHoldsOtherContent], Kinds(decision));
            Assert.Contains(decision.Findings, finding => finding.Description.StartsWith(other.FilePath, StringComparison.Ordinal));
            Assert.Contains(decision.Findings, finding => finding.Description.StartsWith(noChecksum.FilePath, StringComparison.Ordinal) && finding.Description.Contains("no stored checksum"));

            // Its own file, of the right size, isn't other content; one of another size is.
            var sized = GenerationChecks.Evaluate(WithCycle(BetweenCycles(), Cycle(files: ours), (ours.FilePath, DestinationFileState.Complete(new StoredChecksum(ChecksumAlgorithm.Sha256, ours.Sha256), ours.ByteSize + 1))));
            Assert.Equal([GenerationFindings.NameHoldsOtherContent], Kinds(sized));

            Assert.Throws<ArgumentException>(() => GenerationChecks.Evaluate(WithCycle(BetweenCycles(), Cycle(files: ours))));
        }

        [Fact]
        public void MorePendingCyclesThanOne_OrFilesOfNone_RefuseToStart()
        {
            var two = BetweenCycles() with { Pending = new PendingState([Cycle(), Cycle() with { Cycle = Cycle().Cycle with { CycleNumber = 42 } }], []) };
            Assert.Contains("2 cycles", Assert.Throws<StartupRefusedException>(() => GenerationChecks.Evaluate(two)).Message);

            var stray = BetweenCycles() with { Pending = new PendingState([], [DataFile("LogRecords2/2026-10-22/a.parquet")]) };
            Assert.Contains("of no pending cycle", Assert.Throws<StartupRefusedException>(() => GenerationChecks.Evaluate(stray)).Message);
        }

        [Fact]
        public void AStreamAheadOfItsCursor_TakesTheMarkersPosition_WhenTheDatabaseHoldsThatEntry()
        {
            var lastConsumed = Marker().Streams["LogRecords2"].LastConsumed;
            var decision = GenerationChecks.Evaluate(WithRows(WithCursor(BetweenCycles(), "LogRecords2", 700), Row(lastConsumed)));
            Assert.Equal(GenerationDecisionKind.CarryOn, decision.Kind);
            Assert.Equal([new StreamEffect("LogRecords2", "LogRecordProcessor2", lastConsumed)], decision.AdoptedCursors);
        }

        [Theory]
        [InlineData("gone")]
        [InlineData("other batch")]
        [InlineData("other stream")]
        public void AStreamAheadOfItsCursor_StopsAndAsks_WhenTheDatabaseDoesntHoldThatEntry(string row)
        {
            var lastConsumed = Marker().Streams["LogRecords2"].LastConsumed;
            var inputs = WithCursor(BetweenCycles(), "LogRecords2", 700);
            inputs = row switch
            {
                "gone" => inputs,
                "other batch" => WithRows(inputs, Row(lastConsumed with { RecordCount = lastConsumed.RecordCount + 1 })),
                "other stream" => WithRows(inputs, Row(lastConsumed, "StatusData2", "StatusDataProcessor2")),
                _ => throw new ArgumentOutOfRangeException(nameof(row)),
            };
            var decision = GenerationChecks.Evaluate(inputs);
            Assert.Equal(GenerationDecisionKind.StopAndAsk, decision.Kind);
            Assert.Equal([GenerationFindings.StreamAheadMismatch], Kinds(decision));
            Assert.Empty(decision.AdoptedCursors);
        }

        [Fact]
        public void TheStreamCheck_RunsOnTheCursorsAsThePendingCycleLeavesThem()
        {
            // The cycle being finished moves LogRecords2 to 830, past the marker's 811: nothing to check.
            var behind = WithCursor(BetweenCycles(), "LogRecords2", 700);
            var path = "LogRecords2/2026-10-22/a.parquet";
            var finishing = GenerationChecks.Evaluate(WithCycle(behind, Cycle(files: DataFile(path)), (path, DestinationFileState.Absent)));
            Assert.Equal(GenerationDecisionKind.CarryOn, finishing.Kind);
            Assert.Empty(finishing.AdoptedCursors);

            // Discarded, its effects don't count: the marker is ahead of today's cursor, with no row to match.
            var discarded = GenerationChecks.Evaluate(WithCycle(behind, Cycle(generation: Marker().Generation - 1)));
            Assert.Equal([GenerationFindings.StreamAheadMismatch], Kinds(discarded));
        }

        [Fact]
        public void TheRunPositionChecks()
        {
            var marker = Marker();
            Assert.Equal([GenerationFindings.MaxPositionNotIssued], Kinds(GenerationChecks.Evaluate(BetweenCycles() with { IssuedIdentity = 811 })));
            Assert.Equal([GenerationFindings.MaxPositionNotIssued], Kinds(GenerationChecks.Evaluate(BetweenCycles() with { IssuedIdentity = null })));
            Assert.Empty(GenerationChecks.Evaluate(BetweenCycles() with { IssuedIdentity = 812 }).Findings);

            // LogRecords2's runs published tag 790. Above the cursor, the row with that id must be the one it came from.
            var tagged = marker.Runs["LogRecords2"].MaxTagFingerprint;
            var aheadOfTag = WithMarker(BetweenCycles(), marker with { Streams = new Dictionary<string, MarkerStream>(marker.Streams) { ["LogRecords2"] = marker.Streams["LogRecords2"] with { LastConsumed = tagged with { Id = 700 } } } });
            var below = WithCursor(aheadOfTag, "LogRecords2", 700);
            Assert.Empty(GenerationChecks.Evaluate(below).Findings);
            Assert.Empty(GenerationChecks.Evaluate(WithRows(below, Row(tagged))).Findings);
            var reused = GenerationChecks.Evaluate(WithRows(below, Row(tagged with { StampMax = tagged.StampMax.AddSeconds(1) })));
            Assert.Equal([GenerationFindings.RunTagMismatch], Kinds(reused));

            // At or below the cursor the stream check covers it.
            Assert.Empty(GenerationChecks.Evaluate(WithRows(BetweenCycles(), Row(tagged with { RecordCount = 1 }))).Findings);
        }

        [Fact]
        public void TheCode_ConfirmsANewGeneration_IgnoringCaseAndSpaces()
        {
            var inputs = BetweenCycles() with { Source = "another_fleet" };
            var asked = GenerationChecks.Evaluate(inputs);
            Assert.Equal(GenerationDecisionKind.StopAndAsk, asked.Kind);

            var confirmed = GenerationChecks.Evaluate(inputs with { ConfirmationSetting = $"  {asked.ConfirmationCode.ToLowerInvariant()} " });
            Assert.Equal(GenerationDecisionKind.StartGeneration, confirmed.Kind);
            Assert.Equal(GenerationChecks.ConfirmedReason, confirmed.GenerationReason);
            Assert.Equal(ConfirmationState.Confirmed, confirmed.Confirmation);
            Assert.Equal(asked.ConfirmationCode, confirmed.ConfirmationCode);
        }

        [Fact]
        public void ACodeForAnotherSituation_StillStopsAndAsks_AndOneWithNothingToConfirm_IsRemovable()
        {
            var otherSituation = GenerationChecks.Evaluate(BetweenCycles() with { Source = "another_fleet", ConfirmationSetting = "0123456789" });
            Assert.Equal(GenerationDecisionKind.StopAndAsk, otherSituation.Kind);
            Assert.Equal(ConfirmationState.ForAnotherSituation, otherSituation.Confirmation);

            var nothing = GenerationChecks.Evaluate(BetweenCycles() with { ConfirmationSetting = "0123456789" });
            Assert.Equal(GenerationDecisionKind.CarryOn, nothing.Kind);
            Assert.Equal(ConfirmationState.Removable, nothing.Confirmation);
        }

        [Fact]
        public void AConfirmedConflict_StartsAGeneration_AndKeepsTheCycleForTheDiscardAfterTheReservation()
        {
            var inputs = WithCycle(BetweenCycles(), Cycle(logNumber: 41));
            var asked = GenerationChecks.Evaluate(inputs);
            var confirmed = GenerationChecks.Evaluate(inputs with { ConfirmationSetting = asked.ConfirmationCode });
            Assert.Equal(GenerationDecisionKind.StartGeneration, confirmed.Kind);
            Assert.Equal(PendingCycleDisposition.Conflict, confirmed.PendingCycle.Disposition);
            Assert.Equal(PendingCycleId, confirmed.PendingCycle.Cycle.Cycle.CycleId);
        }

        [Fact]
        public void TheCode_HoldsNothingTheAdapterMoves()
        {
            // The identity rises with every batch while the operator reads the refusal.
            Assert.Equal(
                GenerationChecks.Evaluate(BetweenCycles() with { IssuedIdentity = 500 }).ConfirmationCode,
                GenerationChecks.Evaluate(BetweenCycles() with { IssuedIdentity = 700 }).ConfirmationCode);

            // A rewound sequence can bring the row with the marker's id into being.
            var lastConsumed = Marker().Streams["LogRecords2"].LastConsumed;
            var ahead = WithCursor(BetweenCycles(), "LogRecords2", 700);
            Assert.Equal(
                GenerationChecks.Evaluate(ahead).ConfirmationCode,
                GenerationChecks.Evaluate(WithRows(ahead, Row(lastConsumed with { RecordCount = 3 }))).ConfirmationCode);

            // What it compared does change it.
            Assert.NotEqual(GenerationChecks.Evaluate(ahead).ConfirmationCode, GenerationChecks.Evaluate(WithCursor(BetweenCycles(), "LogRecords2", 701)).ConfirmationCode);
        }

        [Fact]
        public void GcapBehindTheMarker_IsReported_WhenTheMarkerHoldsCyclesItNeverApplied()
        {
            var decision = GenerationChecks.Evaluate(BetweenCycles() with { Instance = Gcap() with { LastAppliedLogNumber = 39 } });
            Assert.Equal(GenerationDecisionKind.CarryOn, decision.Kind);
            Assert.True(decision.GcapBehindMarker);
        }
    }
}
