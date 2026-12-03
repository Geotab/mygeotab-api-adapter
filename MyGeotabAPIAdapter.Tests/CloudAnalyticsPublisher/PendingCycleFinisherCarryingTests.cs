using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using System;
using System.Collections.Generic;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The marker content a cycle's step 4 carries (<see cref="PendingCycleFinisher.Carrying"/>): the highest position
    /// published is never lowered. A repair cycle that comes after later stream cycles publishes at an id below the highest
    /// position already published; if the marker's highest position fell to the repair's id, the restore check that compares
    /// a run's tag with that position (<c>GenerationChecks.CheckRunPositions</c>) would be weakened.
    /// </summary>
    public sealed class PendingCycleFinisherCarryingTests
    {
        static readonly DateTime T = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);

        static MarkerContent Marker(long? maxPosition) => new(
            Guid.NewGuid(), Guid.NewGuid(), "test", 1, "token", "first", T, 4, 4, Guid.NewGuid(), null, null,
            new Dictionary<string, MarkerStream>(),
            new Dictionary<string, MarkerRuns> { ["LogRecords2"] = new MarkerRuns(1, null, null) },
            maxPosition, "5.3.0.0", T, "write", 7);

        static PendingCycleRow Cycle() => new(5, Guid.NewGuid(), 5, 1, "token", "7", "{}", "[]");

        static PendingFileRow File(OutputKind kind, long position) => new(
            1, 5, PendingFileRole.Data, "file.parquet", "LogRecords2", kind, kind == OutputKind.Stream ? "LogRecordProcessor2" : null,
            position, position, kind == OutputKind.Stream ? null : 2, 1, 1, null, null, null, 1, 1, "sha", "md5", PendingFileState.Written);

        static MarkerContent Carry(MarkerContent content, params PendingFileRow[] files) =>
            PendingCycleFinisher.Carrying(content, Cycle(), new CycleEffects([], []), files);

        [Fact]
        public void ARepairBelowTheHighestPositionPublished_LeavesThatPositionAsItWas()
        {
            var carried = Carry(Marker(100), File(OutputKind.Repair, 50));

            Assert.Equal(100, carried.MaxPosition);
            Assert.Equal(50, carried.Runs["LogRecords2"].MaxTag);
        }

        [Fact]
        public void AFileAboveTheHighestPositionPublished_RaisesIt()
        {
            Assert.Equal(150, Carry(Marker(100), File(OutputKind.Stream, 150)).MaxPosition);
            Assert.Equal(150, Carry(Marker(100), File(OutputKind.Repair, 50), File(OutputKind.Stream, 150)).MaxPosition);
        }

        [Fact]
        public void ACycleWithNoPositionedFile_KeepsTheMarkersPosition()
        {
            Assert.Equal(100, Carry(Marker(100)).MaxPosition);
            Assert.Null(Carry(Marker(null)).MaxPosition);
            Assert.Equal(50, Carry(Marker(null), File(OutputKind.Repair, 50)).MaxPosition);
        }
    }
}
