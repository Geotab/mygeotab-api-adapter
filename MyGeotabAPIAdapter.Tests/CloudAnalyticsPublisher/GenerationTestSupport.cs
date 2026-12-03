using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// A crash a test injects at a <see cref="FaultPoint"/>: the publisher's objects are then dropped, and a fresh
    /// publisher starts on the same state and destination.
    /// </summary>
    sealed class SimulatedCrashException(FaultPoint point) : Exception($"A simulated crash after {point}.")
    {
        public FaultPoint Point { get; } = point;
    }

    /// <summary>
    /// The tests' <see cref="ICycleFaults"/>: records every point reached, and crashes once at <see cref="CrashAt"/>, the
    /// <see cref="CrashAtOccurrence"/>-th time it's reached.
    /// </summary>
    sealed class TestCycleFaults : ICycleFaults
    {
        readonly object sync = new();

        public FaultPoint? CrashAt { get; set; }

        public int CrashAtOccurrence { get; set; } = 1;

        public List<FaultPoint> Points { get; } = new();

        /// <summary>Runs at each point reached, before any crash there, so a test can change the world at that
        /// moment.</summary>
        public Action<FaultPoint> OnReached { get; set; }

        public void Reached(FaultPoint point)
        {
            lock (sync)
            {
                Points.Add(point);
                OnReached?.Invoke(point);
                if (CrashAt == point && Points.Count(reached => reached == point) == CrashAtOccurrence)
                {
                    CrashAt = null;
                    throw new SimulatedCrashException(point);
                }
            }
        }
    }

    /// <summary>
    /// The adapter tables' small reads, in memory.
    /// </summary>
    sealed class InMemorySourceState : ISourceStateReader
    {
        public DateTime? OldestVersionRowUtc { get; set; } = new DateTime(2026, 1, 5, 10, 30, 0, DateTimeKind.Utc);

        public string AdapterDatabaseVersion { get; set; } = "5.3.0.0";

        public List<TrackingRow> TrackingRows { get; } = new();

        public DateTime DatabaseUtcNow { get; set; } = new DateTime(2026, 10, 14, 12, 0, 0, DateTimeKind.Utc);

        public Task<DateTime?> ReadClearFingerprintAsync(CancellationToken cancellationToken) => Task.FromResult(OldestVersionRowUtc);

        public Task<string> ReadAdapterDatabaseVersionAsync(CancellationToken cancellationToken) => Task.FromResult(AdapterDatabaseVersion);

        /// <summary>Runs before each read of the tracking rows, as a write landing then would.</summary>
        public Action OnReadTrackingRows { get; set; }

        public Task<IReadOnlyList<TrackingRow>> ReadTrackingRowsAsync(CancellationToken cancellationToken)
        {
            OnReadTrackingRows?.Invoke();
            return Task.FromResult<IReadOnlyList<TrackingRow>>(TrackingRows.ToList());
        }

        public Task<DateTime> ReadDatabaseUtcNowAsync(CancellationToken cancellationToken) => Task.FromResult(DatabaseUtcNow);

        /// <summary>Each partitioned table's boundaries, ascending; a table not named has none.</summary>
        public Dictionary<string, IReadOnlyList<DateTime>> PartitionBoundaries { get; } = new(StringComparer.Ordinal);

        public string PartitionInterval { get; set; } = "monthly";

        public Task<IReadOnlyList<DateTime>> ReadPartitionBoundariesAsync(string tableName, CancellationToken cancellationToken) =>
            Task.FromResult(PartitionBoundaries.TryGetValue(tableName, out var boundaries) ? boundaries : (IReadOnlyList<DateTime>)[]);

        public Task<string> ReadPartitionIntervalAsync(CancellationToken cancellationToken) => Task.FromResult(PartitionInterval);

        /// <summary>A partitioned table's lowest key, as an export reads it; none by default.</summary>
        public Func<TableDeclaration, DateTime?> LowestKey { get; set; } = _ => null;

        public Task<DateTime?> ReadLowestKeyAsync(TableDeclaration table, CancellationToken cancellationToken) => Task.FromResult(LowestKey(table));
    }

    /// <summary>
    /// First starts for the tests that don't look at runs.
    /// </summary>
    static class FirstStarts
    {
        /// <summary>A first start of no table: it registers nothing and covers nothing.</summary>
        public static FirstStartPlanner None(InMemoryPublisherState state, ISourceStateReader source) => new(state, state, source, new FirstStartSettings([], ExportStart.None), TimeProvider.System);
    }

    /// <summary>
    /// A stand-in for the cycle's recovery, until the cycle exists: it announces and swaps the marker as a finished cycle
    /// would, and applies the cycle in <c>gcap</c>, without touching any file.
    /// </summary>
    sealed class SimulatedPendingCycleFinisher(MarkerStore markers, IPublisherStateStore state) : IPendingCycleFinisher
    {
        public List<(long CycleNumber, PendingCycleDisposition Disposition, bool WithoutEffects)> Calls { get; } = new();

        public async Task<MarkerRead> FinishAsync(PendingCycleRecord cycle, PendingCycleDisposition disposition, bool withoutEffects, MarkerRead marker, CancellationToken cancellationToken)
        {
            Calls.Add((cycle.Cycle.CycleNumber, disposition, withoutEffects));
            var current = marker;
            if (disposition == PendingCycleDisposition.FinishFromAnnouncement)
            {
                current = await markers.SwapAsync(current, current.Content with { AnnouncedCycleId = cycle.Cycle.CycleId, AnnouncedLogNumber = cycle.Cycle.LogNumber }, cancellationToken);
            }
            if (disposition != PendingCycleDisposition.FinishFromApply)
            {
                current = await markers.SwapAsync(current, current.Content with
                {
                    LogNumber = cycle.Cycle.LogNumber,
                    CycleNumber = cycle.Cycle.CycleNumber,
                    CycleId = cycle.Cycle.CycleId,
                    AnnouncedCycleId = null,
                    AnnouncedLogNumber = null,
                }, cancellationToken);
            }
            await state.CompleteCycleAsync(cycle.Cycle.CycleNumber, withoutEffects ? CycleEffects.None : CycleEffects.Parse(cycle.Cycle.Effects), cycle.Cycle.LogNumber, cancellationToken);
            return current;
        }
    }
}
