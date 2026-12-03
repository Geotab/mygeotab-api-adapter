using Dapper;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using System.Data.Common;
using System.Globalization;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql
{
    /// <summary>
    /// The publisher's state in <c>gcap</c>, on PostgreSQL or SQL Server, each write in one transaction of its own
    /// connection, as the publisher's login. Every time a coordination write records comes from the database's clock;
    /// every date-time parameter is typed (<see cref="DbParameters"/>).
    /// </summary>
    public sealed class PublisherStateStore : IPublisherStateStore
    {
        /// <summary>
        /// The timeout of each statement, in seconds.
        /// </summary>
        public const int CommandTimeoutSeconds = 30;

        readonly IDatabaseUnitOfWorkContext context;
        readonly Statements sql;

        /// <summary>
        /// Initializes a new instance of the <see cref="PublisherStateStore"/> class.
        /// </summary>
        /// <param name="context">The context whose standalone connections, as the publisher's login, the store opens.</param>
        public PublisherStateStore(IDatabaseUnitOfWorkContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            this.context = context;
            sql = Statements.For(context.ProviderType);
        }

        /// <inheritdoc/>
        public async Task<PublisherInstanceRow> ReadInstanceAsync(CancellationToken cancellationToken)
        {
            await using var connection = await PublisherConnections.OpenAsync(context);
            var row = await connection.QuerySingleOrDefaultAsync<InstanceRow>(Command(sql.ReadInstance, null, null, cancellationToken))
                ?? throw new InvalidOperationException("gcap.PublisherInstance has no row: the gcap schema isn't installed completely.");
            return new PublisherInstanceRow(
                row.InstanceId,
                row.DestinationId,
                row.SourceName,
                DbParameters.AsUtc(row.ClearFingerprintUtc),
                row.PendingGeneration,
                row.PendingGenerationToken,
                row.PendingGenerationReason,
                row.ResetPending,
                DbParameters.AsUtc(row.LastResetUtc),
                row.LastReexportRequestId,
                row.LastAppliedLogNumber);
        }

        /// <inheritdoc/>
        public async Task<IReadOnlyList<StreamProgressRow>> ReadStreamProgressAsync(CancellationToken cancellationToken)
        {
            await using var connection = await PublisherConnections.OpenAsync(context);
            var rows = await connection.QueryAsync<ProgressRow>(Command(sql.ReadStreamProgress, null, null, cancellationToken));
            return rows.Select(row => new StreamProgressRow(row.TableName, row.ServiceId, row.LastConsumedId)).ToList();
        }

        /// <inheritdoc/>
        public async Task EnsureStreamProgressAsync(IReadOnlyList<GcapStream> streams, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(streams);
            await InTransactionAsync(async (connection, transaction) =>
            {
                foreach (var stream in streams)
                {
                    await connection.ExecuteAsync(Command(sql.EnsureStreamProgress, new { stream.TableName, stream.ServiceId }, transaction, cancellationToken));
                }
            }, cancellationToken);
        }

        /// <inheritdoc/>
        public async Task<IReadOnlyList<PublishedTableRow>> ReadPublishedTablesAsync(CancellationToken cancellationToken)
        {
            await using var connection = await PublisherConnections.OpenAsync(context);
            var rows = await connection.QueryAsync<PublishedRow>(Command(sql.ReadPublishedTables, null, null, cancellationToken));
            return rows.Select(row => new PublishedTableRow(row.TableName, row.Enabled, DbParameters.AsUtc(row.EnabledChangedUtc), DbParameters.AsUtc(row.SkippedKeyMin), DbParameters.AsUtc(row.LastSnapshotStartedUtc))).ToList();
        }

        /// <inheritdoc/>
        public async Task EnsurePublishedTablesAsync(IReadOnlyDictionary<string, bool> switches, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(switches);
            await InTransactionAsync(async (connection, transaction) =>
            {
                foreach (var (tableName, enabled) in switches.OrderBy(entry => entry.Key, StringComparer.Ordinal))
                {
                    await connection.ExecuteAsync(Command(sql.EnsurePublishedTable, new { TableName = tableName, Enabled = enabled }, transaction, cancellationToken));
                }
            }, cancellationToken);
        }

        /// <inheritdoc/>
        public async Task<PendingState> ReadPendingAsync(CancellationToken cancellationToken)
        {
            await using var connection = await PublisherConnections.OpenAsync(context);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            var cycles = (await connection.QueryAsync<CycleRow>(Command(sql.ReadPendingCycles, null, transaction, cancellationToken))).ToList();
            var files = (await connection.QueryAsync<FileRow>(Command(sql.ReadPendingFiles, null, transaction, cancellationToken))).Select(ToRecord).ToList();
            await transaction.CommitAsync(cancellationToken);
            var cycleNumbers = cycles.Select(cycle => cycle.CycleNumber).ToHashSet();
            return new PendingState(
                cycles.Select(cycle => new PendingCycleRecord(
                    new PendingCycleRow(cycle.CycleNumber, cycle.CycleId, cycle.LogNumber, cycle.Generation, cycle.GenerationToken, cycle.ExpectedMarkerVersion, cycle.Effects, cycle.LogEvents),
                    files.Where(file => file.CycleNumber == cycle.CycleNumber).ToList())).ToList(),
                files.Where(file => cycleNumbers.Contains(file.CycleNumber) == false).ToList());
        }

        /// <inheritdoc/>
        public async Task<IReadOnlyList<PendingFileRow>> RecordCycleAsync(PendingCycleRow cycle, IReadOnlyList<PendingFileRow> files, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(cycle);
            ArgumentNullException.ThrowIfNull(files);
            if (files.Any(file => file.CycleNumber != cycle.CycleNumber))
            {
                throw new ArgumentException("Every file must belong to the cycle recorded.", nameof(files));
            }
            var recorded = new List<PendingFileRow>(files.Count);
            await InTransactionAsync(async (connection, transaction) =>
            {
                var pending = await connection.ExecuteScalarAsync<long>(Command(sql.CountPendingCycles, null, transaction, cancellationToken));
                if (pending != 0)
                {
                    throw new InvalidOperationException($"A cycle is pending already ({pending.ToString(CultureInfo.InvariantCulture)} in gcap.PendingCycle); a new one is recorded only once it's applied or discarded.");
                }
                await connection.ExecuteAsync(Command(sql.InsertPendingCycle, new
                {
                    cycle.CycleNumber,
                    cycle.CycleId,
                    cycle.LogNumber,
                    cycle.Generation,
                    cycle.GenerationToken,
                    cycle.ExpectedMarkerVersion,
                    cycle.Effects,
                    cycle.LogEvents,
                }, transaction, cancellationToken));
                foreach (var file in files)
                {
                    var id = await connection.ExecuteScalarAsync<long>(Command(sql.InsertPendingFile, FileParameters(file), transaction, cancellationToken));
                    recorded.Add(file with { Id = id });
                }
            }, cancellationToken);
            return recorded;
        }

        /// <inheritdoc/>
        public async Task MarkFileWrittenAsync(long fileId, CancellationToken cancellationToken)
        {
            await using var connection = await PublisherConnections.OpenAsync(context);
            if (await ExecuteCountingRowsAsync(connection, null, sql.MarkFileWritten, new { Id = fileId }, cancellationToken) != 1)
            {
                throw new InvalidOperationException($"Pending file {fileId.ToString(CultureInfo.InvariantCulture)} isn't recorded.");
            }
        }

        /// <inheritdoc/>
        public async Task UpdateRebuiltFileAsync(PendingFileRow file, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(file);
            await using var connection = await PublisherConnections.OpenAsync(context);
            var parameters = new DynamicParameters(new { file.Id, file.RecordCount, file.ByteSize, file.Sha256, file.Md5 })
                .AddDateTime("KeyFrom", file.KeyFrom)
                .AddDateTime("KeyTo", file.KeyTo);
            if (await ExecuteCountingRowsAsync(connection, null, sql.UpdateRebuiltFile, parameters, cancellationToken) != 1)
            {
                throw new InvalidOperationException($"Pending file {file.Id.ToString(CultureInfo.InvariantCulture)} isn't recorded.");
            }
        }

        /// <inheritdoc/>
        public async Task<bool> CompleteCycleAsync(long cycleNumber, CycleEffects effects, long logNumber, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(effects);
            var completed = false;
            await InTransactionAsync(async (connection, transaction) =>
            {
                await connection.ExecuteAsync(Command(sql.DeletePendingFiles, new { CycleNumber = cycleNumber }, transaction, cancellationToken));
                if (await ExecuteCountingRowsAsync(connection, transaction, sql.DeletePendingCycle, new { CycleNumber = cycleNumber }, cancellationToken) == 0)
                {
                    // Applied already: a commit whose response was lost, then retried.
                    return false;
                }
                await ApplyAsync(connection, transaction, effects, cancellationToken);
                await connection.ExecuteAsync(Command(sql.SetLastAppliedLogNumber, new { LogNumber = logNumber }, transaction, cancellationToken));
                completed = true;
                return true;
            }, cancellationToken);
            return completed;
        }

        /// <inheritdoc/>
        public async Task ApplyEffectsAsync(CycleEffects effects, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(effects);
            await InTransactionAsync((connection, transaction) => ApplyAsync(connection, transaction, effects, cancellationToken), cancellationToken);
        }

        /// <inheritdoc/>
        public async Task DiscardPendingCycleAsync(long cycleNumber, CancellationToken cancellationToken)
        {
            await InTransactionAsync(async (connection, transaction) =>
            {
                await connection.ExecuteAsync(Command(sql.DeletePendingFiles, new { CycleNumber = cycleNumber }, transaction, cancellationToken));
                await connection.ExecuteAsync(Command(sql.DeletePendingCycle, new { CycleNumber = cycleNumber }, transaction, cancellationToken));
            }, cancellationToken);
        }

        /// <inheritdoc/>
        public async Task RecordPendingGenerationAsync(long generation, string token, string reason, CancellationToken cancellationToken)
        {
            await using var connection = await PublisherConnections.OpenAsync(context);
            await ExecuteOneRowAsync(connection, null, sql.RecordPendingGeneration, new { Generation = generation, Token = token, Reason = reason }, cancellationToken);
        }

        /// <inheritdoc/>
        public async Task ClearPendingGenerationAsync(CancellationToken cancellationToken)
        {
            await using var connection = await PublisherConnections.OpenAsync(context);
            await ExecuteOneRowAsync(connection, null, sql.ClearPendingGeneration, null, cancellationToken);
        }

        /// <inheritdoc/>
        public async Task CompleteGenerationStartAsync(GenerationStartRecord start, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(start);
            await InTransactionAsync(async (connection, transaction) =>
            {
                var parameters = new DynamicParameters(new { start.Generation, start.DestinationId, start.SourceName, start.LastAppliedLogNumber })
                    .AddDateTime("ClearFingerprintUtc", start.ClearFingerprintUtc);
                if (await ExecuteCountingRowsAsync(connection, transaction, sql.CompleteGenerationStart, parameters, cancellationToken) != 1)
                {
                    throw new InvalidOperationException($"Generation {start.Generation.ToString(CultureInfo.InvariantCulture)} isn't the one gcap.PublisherInstance has pending.");
                }
                await connection.ExecuteAsync(Command(sql.AbandonUnfinishedRuns, null, transaction, cancellationToken));
                await InsertRunsAsync(connection, transaction, start.Runs, cancellationToken);
                foreach (var cover in start.Covers)
                {
                    var covered = new DynamicParameters(new { cover.TableName, cover.ServiceId }).AddDateTime("KeyFrom", cover.KeyFrom);
                    await connection.ExecuteAsync(Command(sql.DeleteCoveredSummaries, covered, transaction, cancellationToken));
                }
                foreach (var (tableName, enabled) in start.Switches.OrderBy(entry => entry.Key, StringComparer.Ordinal))
                {
                    await connection.ExecuteAsync(Command(sql.SetTableSwitch, new { TableName = tableName, Enabled = enabled }, transaction, cancellationToken));
                }
                // After the switches, which clear a switched-on table's key.
                foreach (var key in start.SkippedKeys)
                {
                    var lowered = new DynamicParameters(new { key.TableName }).AddDateTime("SkippedKeyMin", key.SkippedKeyMin);
                    if (await ExecuteCountingRowsAsync(connection, transaction, sql.LowerSkippedKeyMin, lowered, cancellationToken) != 1)
                    {
                        throw new InvalidOperationException($"Table {key.TableName} has no row in gcap.PublishedTable, so the generation's start, which lowers its skipped key, isn't recorded.");
                    }
                }
            }, cancellationToken);
        }

        /// <inheritdoc/>
        public async Task RecordClearFingerprintAsync(DateTime? fingerprintUtc, CancellationToken cancellationToken)
        {
            await using var connection = await PublisherConnections.OpenAsync(context);
            await ExecuteOneRowAsync(connection, null, sql.RecordClearFingerprint, new DynamicParameters().AddDateTime("ClearFingerprintUtc", fingerprintUtc), cancellationToken);
        }

        /// <inheritdoc/>
        public async Task<IReadOnlyList<WriterStatusRow>> ReadWriterStatusesAsync(CancellationToken cancellationToken)
        {
            await using var connection = await PublisherConnections.OpenAsync(context);
            var rows = await connection.QueryAsync<StatusRow>(Command(sql.ReadWriterStatuses, null, null, cancellationToken));
            return rows.Select(row => new WriterStatusRow(row.ServiceId, row.MachineName, row.Enabled, DbParameters.AsUtc(row.LastTrackingUtc), DbParameters.AsUtc(row.HeartbeatUtc), DbParameters.AsUtc(row.StoppedUtc), DbParameters.AsUtc(row.StartedUtc))).ToList();
        }

        /// <inheritdoc/>
        public async Task<IReadOnlyList<ExportRunRow>> ReadUnfinishedRunsAsync(CancellationToken cancellationToken)
        {
            await using var connection = await PublisherConnections.OpenAsync(context);
            var rows = await connection.QueryAsync<RunRow>(Command(sql.ReadUnfinishedRuns, null, null, cancellationToken));
            return rows.Select(ToRecord).OrderBy(run => run.TableName, StringComparer.Ordinal).ThenBy(run => run.RunNumber).ToList();
        }

        /// <inheritdoc/>
        public async Task<IReadOnlyDictionary<string, int>> ReadLastRunNumbersAsync(CancellationToken cancellationToken)
        {
            await using var connection = await PublisherConnections.OpenAsync(context);
            var rows = await connection.QueryAsync<LastRunNumberRow>(Command(sql.ReadLastRunNumbers, null, null, cancellationToken));
            return rows.ToDictionary(row => row.TableName, row => row.RunNumber, StringComparer.Ordinal);
        }

        /// <inheritdoc/>
        public Task RegisterRunsAsync(IReadOnlyList<NewExportRun> runs, CancellationToken cancellationToken) => RegisterRunsAsync(runs, [], cancellationToken);

        /// <inheritdoc/>
        public Task RegisterRunsAsync(IReadOnlyList<NewExportRun> runs, IReadOnlyList<long> consumedSummaryIds, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(consumedSummaryIds);
            return RegisterRunsAsync(runs, new RunConsumption(consumedSummaryIds, [], []), cancellationToken);
        }

        /// <inheritdoc/>
        public async Task RegisterRunsAsync(IReadOnlyList<NewExportRun> runs, RunConsumption consumption, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(runs);
            ArgumentNullException.ThrowIfNull(consumption);
            consumption.Validate();
            if (runs.Count == 0 && consumption.IsEmpty)
            {
                return;
            }
            if (consumption.SwitchedOff.FirstOrDefault(off => runs.Any(run => string.Equals(run.Request.TableName, off.TableName, StringComparison.Ordinal))) is { } refused)
            {
                throw new ArgumentException($"A registration can't insert a run of {refused.TableName} and switch it off.", nameof(runs));
            }
            await InTransactionAsync(async (connection, transaction) =>
            {
                await InsertRunsAsync(connection, transaction, runs, cancellationToken);
                foreach (var id in consumption.SummaryIds.Distinct())
                {
                    if (await ExecuteCountingRowsAsync(connection, transaction, sql.DeleteSummary, new { Id = id }, cancellationToken) != 1)
                    {
                        throw new InvalidOperationException($"Purge summary {id.ToString(CultureInfo.InvariantCulture)} is gone from gcap.PurgeSummary, so nothing that consumes it is registered.");
                    }
                }
                foreach (var id in consumption.WriterGapIds.Distinct())
                {
                    if (await ExecuteCountingRowsAsync(connection, transaction, sql.DeleteWriterGap, new { Id = id }, cancellationToken) != 1)
                    {
                        throw new InvalidOperationException($"Writer gap {id.ToString(CultureInfo.InvariantCulture)} is gone from gcap.WriterGap, so nothing that consumes it is registered.");
                    }
                }
                foreach (var removed in consumption.RemovedStatuses)
                {
                    // None deleted is fine: the copy came back since the read.
                    var parameters = new DynamicParameters(new { removed.ServiceId, removed.MachineName }).AddDateTime("HeartbeatUtc", removed.HeartbeatUtc);
                    await ExecuteCountingRowsAsync(connection, transaction, sql.DeleteWriterStatus, parameters, cancellationToken);
                }
                foreach (var change in consumption.BoundsChanges)
                {
                    var parameters = new DynamicParameters(new { change.TableName, change.RunNumber, change.GapDetail, WriterGapReason = RunReasons.WriterGap })
                        .AddDateTime("StampMin", change.StampMin)
                        .AddDateTime("KeyMin", change.KeyMin)
                        .AddDateTime("StampMax", change.StampMax)
                        .AddDateTime("KeyMax", change.KeyMax);
                    if (await ExecuteCountingRowsAsync(connection, transaction, sql.ChangeOpenRepairBounds, parameters, cancellationToken) != 1)
                    {
                        throw new InvalidOperationException($"Run {change.RunNumber.ToString(CultureInfo.InvariantCulture)} of {change.TableName} can't take new bounds: it has no row in gcap.ExportRun, it isn't a writer-gap repair that's registered and still open, or the new bounds would raise its start or give it keys it hasn't.");
                    }
                }
                foreach (var key in consumption.SkippedKeys)
                {
                    var parameters = new DynamicParameters(new { key.TableName }).AddDateTime("SkippedKeyMin", key.SkippedKeyMin);
                    if (await ExecuteCountingRowsAsync(connection, transaction, sql.LowerSkippedKeyMin, parameters, cancellationToken) != 1)
                    {
                        throw new InvalidOperationException($"Table {key.TableName} has no row in gcap.PublishedTable, so nothing that lowers its skipped key is registered.");
                    }
                }
                foreach (var off in consumption.SwitchedOff)
                {
                    foreach (var number in off.AbandonedRunNumbers.Distinct())
                    {
                        if (await ExecuteCountingRowsAsync(connection, transaction, sql.AbandonRun, new { off.TableName, RunNumber = number }, cancellationToken) != 1)
                        {
                            throw new InvalidOperationException($"Run {number.ToString(CultureInfo.InvariantCulture)} of {off.TableName} isn't unfinished any more, so nothing that switches its table off is registered.");
                        }
                    }
                    if (await connection.ExecuteScalarAsync<long>(Command(sql.CountUnfinishedRuns, new { off.TableName }, transaction, cancellationToken)) != 0)
                    {
                        throw new InvalidOperationException($"{off.TableName} has an unfinished run that its switch doesn't abandon, so nothing that switches it off is registered.");
                    }
                    var parameters = new DynamicParameters(new { off.TableName }).AddDateTime("KeyNotRead", off.KeyNotRead);
                    if (await ExecuteCountingRowsAsync(connection, transaction, sql.SwitchTableOff, parameters, cancellationToken) != 1)
                    {
                        throw new InvalidOperationException($"Table {off.TableName} has no row in gcap.PublishedTable, or it's switched off already, so nothing that switches it off is registered.");
                    }
                }
                foreach (var on in consumption.SwitchedOn)
                {
                    var parameters = new DynamicParameters(new { on.TableName }).AddDateTime("SkippedKeyMin", on.SkippedKeyMin);
                    if (await ExecuteCountingRowsAsync(connection, transaction, sql.SwitchTableOn, parameters, cancellationToken) != 1)
                    {
                        throw new InvalidOperationException($"Table {on.TableName} has no row in gcap.PublishedTable, it's switched on already, or its skipped key isn't the one read, so nothing that switches it on is registered.");
                    }
                }
                foreach (var replaced in consumption.Replaced)
                {
                    if (await ExecuteCountingRowsAsync(connection, transaction, sql.AbandonRun, new { replaced.TableName, replaced.RunNumber }, cancellationToken) != 1)
                    {
                        throw new InvalidOperationException($"Run {replaced.RunNumber.ToString(CultureInfo.InvariantCulture)} of {replaced.TableName} isn't unfinished any more, so nothing that replaces it is registered.");
                    }
                }
                if (consumption.ReexportRequestId is string requestId && await ExecuteCountingRowsAsync(connection, transaction, sql.RecordReexportRequest, new { RequestId = requestId }, cancellationToken) != 1)
                {
                    throw new InvalidOperationException($"Re-export request '{requestId}' is registered already, so nothing is registered again.");
                }
            }, cancellationToken);
        }

        /// <inheritdoc/>
        public async Task<IReadOnlyList<PurgeSummaryRow>> ReadPurgeSummariesAsync(CancellationToken cancellationToken)
        {
            await using var connection = await PublisherConnections.OpenAsync(context);
            var rows = await connection.QueryAsync<SummaryRow>(Command(sql.ReadPurgeSummaries, null, null, cancellationToken));
            return rows.Select(row => new PurgeSummaryRow(row.Id, row.TableName, row.ServiceId, row.FirstManifestId, row.LastManifestId, row.BatchCount, row.RecordCountTotal,
                DbParameters.AsUtc(row.StampMin), DbParameters.AsUtc(row.StampMax), DbParameters.AsUtc(row.KeyMin), DbParameters.AsUtc(row.KeyMax), row.KeyRanges)).ToList();
        }

        /// <inheritdoc/>
        public async Task<IReadOnlyList<WriterGapRow>> ReadWriterGapsAsync(CancellationToken cancellationToken)
        {
            await using var connection = await PublisherConnections.OpenAsync(context);
            var rows = await connection.QueryAsync<GapRow>(Command(sql.ReadWriterGaps, null, null, cancellationToken));
            return rows.Select(row => new WriterGapRow(row.Id, row.ServiceId, row.TableName, row.MachineName, DbParameters.AsUtc(row.AnnouncedUtc), DbParameters.AsUtc(row.UnannouncedUtc))).ToList();
        }

        /// <inheritdoc/>
        public async Task<IReadOnlyList<ExportRunRow>> ReadWriterGapRepairsAsync(long generation, CancellationToken cancellationToken)
        {
            await using var connection = await PublisherConnections.OpenAsync(context);
            var rows = await connection.QueryAsync<RunRow>(Command(sql.ReadWriterGapRepairs, new { Generation = generation, WriterGapReason = RunReasons.WriterGap }, null, cancellationToken));
            return rows.Select(ToRecord).OrderBy(run => run.TableName, StringComparer.Ordinal).ThenBy(run => run.RunNumber).ToList();
        }

        // Inserts runs, each numbered above every run of its table in gcap.
        async Task InsertRunsAsync(DbConnection connection, DbTransaction transaction, IReadOnlyList<NewExportRun> runs, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(runs);
            foreach (var group in runs.GroupBy(run => run.Request.TableName, StringComparer.Ordinal))
            {
                var last = await connection.ExecuteScalarAsync<int?>(Command(sql.ReadLastRunNumber, new { TableName = group.Key }, transaction, cancellationToken)) ?? 0;
                foreach (var run in group)
                {
                    if (run.RunNumber <= last)
                    {
                        throw new InvalidOperationException($"Run {run.RunNumber.ToString(CultureInfo.InvariantCulture)} of {group.Key} can't be registered: gcap.ExportRun has run {last.ToString(CultureInfo.InvariantCulture)} of that table already, and run numbers only rise.");
                    }
                    last = run.RunNumber;
                }
            }
            foreach (var run in runs)
            {
                await connection.ExecuteAsync(Command(sql.InsertRun, RunParameters(run), transaction, cancellationToken));
            }
        }

        static DynamicParameters RunParameters(NewExportRun run)
        {
            var request = run.Request;
            return new DynamicParameters(new
            {
                request.TableName,
                run.RunNumber,
                Kind = (short)request.Kind,
                request.Reason,
                request.RequestId,
                run.Generation,
                run.PositionTag,
                request.GapDetail,
            })
                .AddDateTime("CutoffFrom", request.CutoffFrom)
                .AddDateTime("KeyMin", request.KeyMin)
                .AddDateTime("KeyMax", request.KeyMax)
                .AddDateTime("StampMin", request.StampMin)
                .AddDateTime("StampMax", request.StampMax)
                .AddDateTime("NextPeriodStart", request.NextPeriodStart);
        }

        static ExportRunRow ToRecord(RunRow row)
        {
            return new ExportRunRow(
                row.TableName,
                row.RunNumber,
                row.Kind is >= 1 and <= 3 ? (RunKind)row.Kind : throw new InvalidDataException($"Run {row.RunNumber.ToString(CultureInfo.InvariantCulture)} of {row.TableName} has Kind {row.Kind.ToString(CultureInfo.InvariantCulture)}."),
                row.Reason,
                row.RequestId,
                row.Generation,
                row.PositionTag,
                DbParameters.AsUtc(row.CutoffFrom),
                DbParameters.AsUtc(row.KeyMin),
                DbParameters.AsUtc(row.KeyMax),
                DbParameters.AsUtc(row.StampMin),
                DbParameters.AsUtc(row.StampMax),
                DbParameters.AsUtc(row.NextPeriodStart),
                row.ResumeAfter,
                row.NextChunkNumber,
                row.RecordsWritten,
                row.State is >= 0 and <= 3 ? (RunState)row.State : throw new InvalidDataException($"Run {row.RunNumber.ToString(CultureInfo.InvariantCulture)} of {row.TableName} has State {row.State.ToString(CultureInfo.InvariantCulture)}."),
                DbParameters.AsUtc(row.RegisteredUtc),
                DbParameters.AsUtc(row.CompletedUtc),
                row.GapDetail);
        }

        async Task ApplyAsync(DbConnection connection, DbTransaction transaction, CycleEffects effects, CancellationToken cancellationToken)
        {
            effects.Validate();
            foreach (var stream in effects.Streams)
            {
                var moved = await ExecuteCountingRowsAsync(connection, transaction, sql.AdvanceCursor, new { stream.TableName, stream.ServiceId, LastConsumedId = stream.LastConsumed.Id }, cancellationToken);
                if (moved != 1)
                {
                    throw new InvalidOperationException($"The cursor of stream {stream.TableName}/{stream.ServiceId} can't move to {stream.LastConsumed.Id.ToString(CultureInfo.InvariantCulture)}: it has no row in gcap.StreamProgress, or it's past that already.");
                }
            }
            foreach (var table in effects.Tables)
            {
                var parameters = new DynamicParameters(new { table.TableName }).AddDateTime("SkippedKeyMin", table.SkippedKeyMin);
                if (await ExecuteCountingRowsAsync(connection, transaction, sql.LowerSkippedKeyMin, parameters, cancellationToken) != 1)
                {
                    throw new InvalidOperationException($"Table {table.TableName} has no row in gcap.PublishedTable.");
                }
            }
            foreach (var run in effects.Runs)
            {
                var parameters = new DynamicParameters(new
                {
                    run.TableName,
                    run.RunNumber,
                    State = (short)run.State,
                    run.ResumeAfter,
                    run.NextChunkNumber,
                    run.RecordsWritten,
                    run.PositionTag,
                    WriterGapReason = RunReasons.WriterGap,
                }).AddDateTime("NextPeriodStart", run.NextPeriodStart);
                if (await ExecuteCountingRowsAsync(connection, transaction, sql.ApplyRunEffect, parameters, cancellationToken) != 1)
                {
                    throw new InvalidOperationException($"Run {run.RunNumber.ToString(CultureInfo.InvariantCulture)} of {run.TableName} can't take this cycle's progress: it has no row in gcap.ExportRun, it's done or abandoned, its tag is another, or the progress is behind what's stored.");
                }
                if (run.SnapshotStartedUtc is DateTime started)
                {
                    var raised = new DynamicParameters(new { run.TableName }).AddDateTime("StartedUtc", started);
                    if (await ExecuteCountingRowsAsync(connection, transaction, sql.RaiseLastSnapshotStarted, raised, cancellationToken) != 1)
                    {
                        throw new InvalidOperationException($"Table {run.TableName} has no row in gcap.PublishedTable.");
                    }
                }
            }
        }

        static DynamicParameters FileParameters(PendingFileRow file)
        {
            return new DynamicParameters(new
            {
                file.CycleNumber,
                FileRole = (short)file.Role,
                file.FilePath,
                file.TableName,
                OutputKind = file.Kind is OutputKind kind ? StoredOutputKind(kind) : (short?)null,
                file.StreamServiceId,
                file.PositionFirst,
                file.PositionLast,
                file.RunNumber,
                file.ChunkNumber,
                file.PartNumber,
                file.ReadBounds,
                file.RecordCount,
                file.ByteSize,
                file.Sha256,
                file.Md5,
                State = (short)file.State,
            })
                .AddDateTime("KeyFrom", file.KeyFrom)
                .AddDateTime("KeyTo", file.KeyTo);
        }

        /// <summary>
        /// <c>gcap.PendingFile.OutputKind</c> for a kind: 1 stream, 2 export, 3 snapshot, 4 repair.
        /// </summary>
        internal static short StoredOutputKind(OutputKind kind) => kind switch
        {
            OutputKind.Stream => 1,
            OutputKind.Export => 2,
            OutputKind.Snapshot => 3,
            OutputKind.Repair => 4,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Not an output kind."),
        };

        /// <summary>
        /// The kind for a <c>gcap.PendingFile.OutputKind</c>.
        /// </summary>
        internal static OutputKind ReadOutputKind(short stored) => stored switch
        {
            1 => OutputKind.Stream,
            2 => OutputKind.Export,
            3 => OutputKind.Snapshot,
            4 => OutputKind.Repair,
            _ => throw new InvalidDataException($"gcap.PendingFile.OutputKind {stored.ToString(CultureInfo.InvariantCulture)} isn't an output kind."),
        };

        static PendingFileRow ToRecord(FileRow row)
        {
            return new PendingFileRow(
                row.Id,
                row.CycleNumber,
                row.FileRole switch
                {
                    1 => PendingFileRole.Data,
                    2 => PendingFileRole.Log,
                    _ => throw new InvalidDataException($"gcap.PendingFile {row.Id.ToString(CultureInfo.InvariantCulture)} has FileRole {row.FileRole.ToString(CultureInfo.InvariantCulture)}."),
                },
                row.FilePath,
                row.TableName,
                row.OutputKind is short kind ? ReadOutputKind(kind) : null,
                row.StreamServiceId,
                row.PositionFirst,
                row.PositionLast,
                row.RunNumber,
                row.ChunkNumber,
                row.PartNumber,
                DbParameters.AsUtc(row.KeyFrom),
                DbParameters.AsUtc(row.KeyTo),
                row.ReadBounds,
                row.RecordCount,
                row.ByteSize,
                row.Sha256,
                row.Md5,
                row.State switch
                {
                    1 => PendingFileState.Recorded,
                    2 => PendingFileState.Written,
                    _ => throw new InvalidDataException($"gcap.PendingFile {row.Id.ToString(CultureInfo.InvariantCulture)} has State {row.State.ToString(CultureInfo.InvariantCulture)}."),
                });
        }

        static CommandDefinition Command(string text, object? parameters, DbTransaction? transaction, CancellationToken cancellationToken)
        {
            return new CommandDefinition(text, parameters, transaction, CommandTimeoutSeconds, cancellationToken: cancellationToken);
        }

        async Task<int> ExecuteCountingRowsAsync(DbConnection connection, DbTransaction? transaction, string text, object? parameters, CancellationToken cancellationToken)
        {
            var command = Command(text, parameters, transaction, cancellationToken);
            return context.ProviderType == DataAccessProviderType.SQLServer
                ? await connection.ExecuteScalarAsync<int>(command)
                : await connection.ExecuteAsync(command);
        }

        async Task ExecuteOneRowAsync(DbConnection connection, DbTransaction? transaction, string text, object? parameters, CancellationToken cancellationToken)
        {
            if (await ExecuteCountingRowsAsync(connection, transaction, text, parameters, cancellationToken) != 1)
            {
                throw new InvalidOperationException("gcap.PublisherInstance has no row: the gcap schema isn't installed completely.");
            }
        }

        async Task InTransactionAsync(Func<DbConnection, DbTransaction, Task> work, CancellationToken cancellationToken)
        {
            await InTransactionAsync(async (connection, transaction) =>
            {
                await work(connection, transaction);
                return true;
            }, cancellationToken);
        }

        /// <summary>
        /// Runs the work in one transaction, committed when it returns true and rolled back when it returns false or
        /// throws.
        /// </summary>
        async Task InTransactionAsync(Func<DbConnection, DbTransaction, Task<bool>> work, CancellationToken cancellationToken)
        {
            await using var connection = await PublisherConnections.OpenAsync(context);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            if (await work(connection, transaction))
            {
                await transaction.CommitAsync(cancellationToken);
            }
            else
            {
                await transaction.RollbackAsync(cancellationToken);
            }
        }

        // Dapper's rows: the columns as the database returns them.
        sealed class InstanceRow
        {
            public Guid InstanceId { get; set; }
            public Guid? DestinationId { get; set; }
            public string? SourceName { get; set; }
            public DateTime? ClearFingerprintUtc { get; set; }
            public long? PendingGeneration { get; set; }
            public string? PendingGenerationToken { get; set; }
            public string? PendingGenerationReason { get; set; }
            public bool ResetPending { get; set; }
            public DateTime? LastResetUtc { get; set; }
            public string? LastReexportRequestId { get; set; }
            public long? LastAppliedLogNumber { get; set; }
        }

        sealed class ProgressRow
        {
            public string TableName { get; set; } = string.Empty;
            public string ServiceId { get; set; } = string.Empty;
            public long LastConsumedId { get; set; }
        }

        sealed class CycleRow
        {
            public long CycleNumber { get; set; }
            public Guid CycleId { get; set; }
            public long LogNumber { get; set; }
            public long Generation { get; set; }
            public string GenerationToken { get; set; } = string.Empty;
            public string ExpectedMarkerVersion { get; set; } = string.Empty;
            public string Effects { get; set; } = string.Empty;
            public string LogEvents { get; set; } = string.Empty;
        }

        sealed class FileRow
        {
            public long Id { get; set; }
            public long CycleNumber { get; set; }
            public short FileRole { get; set; }
            public string FilePath { get; set; } = string.Empty;
            public string? TableName { get; set; }
            public short? OutputKind { get; set; }
            public string? StreamServiceId { get; set; }
            public long? PositionFirst { get; set; }
            public long? PositionLast { get; set; }
            public int? RunNumber { get; set; }
            public int? ChunkNumber { get; set; }
            public int? PartNumber { get; set; }
            public DateTime? KeyFrom { get; set; }
            public DateTime? KeyTo { get; set; }
            public string? ReadBounds { get; set; }
            public long RecordCount { get; set; }
            public long ByteSize { get; set; }
            public string Sha256 { get; set; } = string.Empty;
            public string Md5 { get; set; } = string.Empty;
            public short State { get; set; }
        }

        sealed class RunRow
        {
            public string TableName { get; set; } = string.Empty;
            public int RunNumber { get; set; }
            public short Kind { get; set; }
            public string Reason { get; set; } = string.Empty;
            public string? RequestId { get; set; }
            public long Generation { get; set; }
            public long PositionTag { get; set; }
            public DateTime? CutoffFrom { get; set; }
            public DateTime? KeyMin { get; set; }
            public DateTime? KeyMax { get; set; }
            public DateTime? StampMin { get; set; }
            public DateTime? StampMax { get; set; }
            public DateTime? NextPeriodStart { get; set; }
            public string? ResumeAfter { get; set; }
            public int NextChunkNumber { get; set; }
            public long RecordsWritten { get; set; }
            public short State { get; set; }
            public DateTime RegisteredUtc { get; set; }
            public DateTime? CompletedUtc { get; set; }
            public string? GapDetail { get; set; }
        }

        sealed class SummaryRow
        {
            public long Id { get; set; }
            public string TableName { get; set; } = string.Empty;
            public string ServiceId { get; set; } = string.Empty;
            public long FirstManifestId { get; set; }
            public long LastManifestId { get; set; }
            public int BatchCount { get; set; }
            public long RecordCountTotal { get; set; }
            public DateTime StampMin { get; set; }
            public DateTime StampMax { get; set; }
            public DateTime? KeyMin { get; set; }
            public DateTime? KeyMax { get; set; }
            public string? KeyRanges { get; set; }
        }

        sealed class GapRow
        {
            public long Id { get; set; }
            public string ServiceId { get; set; } = string.Empty;
            public string TableName { get; set; } = string.Empty;
            public string MachineName { get; set; } = string.Empty;
            public DateTime? AnnouncedUtc { get; set; }
            public DateTime UnannouncedUtc { get; set; }
        }

        sealed class LastRunNumberRow
        {
            public string TableName { get; set; } = string.Empty;
            public int RunNumber { get; set; }
        }

        sealed class PublishedRow
        {
            public string TableName { get; set; } = string.Empty;
            public bool Enabled { get; set; }
            public DateTime EnabledChangedUtc { get; set; }
            public DateTime? SkippedKeyMin { get; set; }
            public DateTime? LastSnapshotStartedUtc { get; set; }
        }

        sealed class StatusRow
        {
            public string ServiceId { get; set; } = string.Empty;
            public string MachineName { get; set; } = string.Empty;
            public bool Enabled { get; set; }
            public DateTime? LastTrackingUtc { get; set; }
            public DateTime HeartbeatUtc { get; set; }
            public DateTime? StoppedUtc { get; set; }
            public DateTime StartedUtc { get; set; }
        }

        /// <summary>
        /// Each statement, in one engine's dialect.
        /// </summary>
        internal sealed record Statements(
            string ReadInstance,
            string ReadStreamProgress,
            string EnsureStreamProgress,
            string ReadPendingCycles,
            string ReadPendingFiles,
            string CountPendingCycles,
            string InsertPendingCycle,
            string InsertPendingFile,
            string MarkFileWritten,
            string UpdateRebuiltFile,
            string AdvanceCursor,
            string LowerSkippedKeyMin,
            string SetLastAppliedLogNumber,
            string DeletePendingFiles,
            string DeletePendingCycle,
            string RecordPendingGeneration,
            string ClearPendingGeneration,
            string CompleteGenerationStart,
            string AbandonUnfinishedRuns,
            string DeleteCoveredSummaries,
            string RecordClearFingerprint,
            string ReadWriterStatuses,
            string ReadUnfinishedRuns,
            string ReadLastRunNumbers,
            string ReadLastRunNumber,
            string InsertRun,
            string ApplyRunEffect,
            string ReadPublishedTables,
            string EnsurePublishedTable,
            string RaiseLastSnapshotStarted,
            string ReadPurgeSummaries,
            string DeleteSummary,
            string ReadWriterGaps,
            string DeleteWriterGap,
            string ReadWriterGapRepairs,
            string ChangeOpenRepairBounds,
            string AbandonRun,
            string CountUnfinishedRuns,
            string SwitchTableOff,
            string SwitchTableOn,
            string SetTableSwitch,
            string RecordReexportRequest,
            string DeleteWriterStatus)
        {
            const string FileColumns = "\"id\", \"CycleNumber\", \"FileRole\", \"FilePath\", \"TableName\", \"OutputKind\", \"StreamServiceId\", \"PositionFirst\", \"PositionLast\", \"RunNumber\", \"ChunkNumber\", \"PartNumber\", \"KeyFrom\", \"KeyTo\", \"ReadBounds\", \"RecordCount\", \"ByteSize\", \"Sha256\", \"Md5\", \"State\"";
            const string InsertFileColumns = "\"CycleNumber\", \"FileRole\", \"FilePath\", \"TableName\", \"OutputKind\", \"StreamServiceId\", \"PositionFirst\", \"PositionLast\", \"RunNumber\", \"ChunkNumber\", \"PartNumber\", \"KeyFrom\", \"KeyTo\", \"ReadBounds\", \"RecordCount\", \"ByteSize\", \"Sha256\", \"Md5\", \"State\"";
            const string MsFileColumns = "[id], [CycleNumber], [FileRole], [FilePath], [TableName], [OutputKind], [StreamServiceId], [PositionFirst], [PositionLast], [RunNumber], [ChunkNumber], [PartNumber], [KeyFrom], [KeyTo], [ReadBounds], [RecordCount], [ByteSize], [Sha256], [Md5], [State]";
            const string MsInsertFileColumns = "[CycleNumber], [FileRole], [FilePath], [TableName], [OutputKind], [StreamServiceId], [PositionFirst], [PositionLast], [RunNumber], [ChunkNumber], [PartNumber], [KeyFrom], [KeyTo], [ReadBounds], [RecordCount], [ByteSize], [Sha256], [Md5], [State]";
            const string InsertFileValues = "@CycleNumber, @FileRole, @FilePath, @TableName, @OutputKind, @StreamServiceId, @PositionFirst, @PositionLast, @RunNumber, @ChunkNumber, @PartNumber, @KeyFrom, @KeyTo, @ReadBounds, @RecordCount, @ByteSize, @Sha256, @Md5, @State";
            const string RunColumns = "\"TableName\", \"RunNumber\", \"Kind\", \"Reason\", \"RequestId\", \"Generation\", \"PositionTag\", \"CutoffFrom\", \"KeyMin\", \"KeyMax\", \"StampMin\", \"StampMax\", \"NextPeriodStart\", \"ResumeAfter\", \"NextChunkNumber\", \"RecordsWritten\", \"State\", \"RegisteredUtc\", \"CompletedUtc\", \"GapDetail\"";
            const string MsRunColumns = "[TableName], [RunNumber], [Kind], [Reason], [RequestId], [Generation], [PositionTag], [CutoffFrom], [KeyMin], [KeyMax], [StampMin], [StampMax], [NextPeriodStart], [ResumeAfter], [NextChunkNumber], [RecordsWritten], [State], [RegisteredUtc], [CompletedUtc], [GapDetail]";
            const string PgNow = "clock_timestamp() AT TIME ZONE 'UTC'";
            const string MsNow = "SYSUTCDATETIME()";

            public static Statements For(DataAccessProviderType providerType) => providerType switch
            {
                DataAccessProviderType.PostgreSQL => PostgreSql,
                DataAccessProviderType.SQLServer => SqlServer,
                _ => throw new NotSupportedException($"The '{providerType}' DataAccessProviderType is not supported."),
            };

            static readonly Statements PostgreSql = new(
                ReadInstance: "SELECT \"InstanceId\", \"DestinationId\", \"SourceName\", \"ClearFingerprintUtc\", \"PendingGeneration\", \"PendingGenerationToken\", \"PendingGenerationReason\", \"ResetPending\", \"LastResetUtc\", \"LastReexportRequestId\", \"LastAppliedLogNumber\" FROM gcap.\"PublisherInstance\" WHERE \"id\" = 1;",
                ReadStreamProgress: "SELECT \"TableName\", \"ServiceId\", \"LastConsumedId\" FROM gcap.\"StreamProgress\";",
                EnsureStreamProgress: $"INSERT INTO gcap.\"StreamProgress\" (\"TableName\", \"ServiceId\", \"LastConsumedId\", \"RecordLastChangedUtc\") VALUES (@TableName, @ServiceId, 0, {PgNow}) ON CONFLICT (\"TableName\", \"ServiceId\") DO NOTHING;",
                ReadPendingCycles: "SELECT \"CycleNumber\", \"CycleId\", \"LogNumber\", \"Generation\", \"GenerationToken\", \"ExpectedMarkerVersion\", \"Effects\", \"LogEvents\" FROM gcap.\"PendingCycle\" ORDER BY \"CycleNumber\";",
                ReadPendingFiles: $"SELECT {FileColumns} FROM gcap.\"PendingFile\" ORDER BY \"id\";",
                CountPendingCycles: "SELECT COUNT(*) FROM gcap.\"PendingCycle\";",
                InsertPendingCycle: "INSERT INTO gcap.\"PendingCycle\" (\"CycleNumber\", \"CycleId\", \"LogNumber\", \"Generation\", \"GenerationToken\", \"ExpectedMarkerVersion\", \"Effects\", \"LogEvents\") VALUES (@CycleNumber, @CycleId, @LogNumber, @Generation, @GenerationToken, @ExpectedMarkerVersion, @Effects, @LogEvents);",
                InsertPendingFile: $"INSERT INTO gcap.\"PendingFile\" ({InsertFileColumns}) VALUES ({InsertFileValues}) RETURNING \"id\";",
                MarkFileWritten: "UPDATE gcap.\"PendingFile\" SET \"State\" = 2 WHERE \"id\" = @Id;",
                UpdateRebuiltFile: "UPDATE gcap.\"PendingFile\" SET \"RecordCount\" = @RecordCount, \"ByteSize\" = @ByteSize, \"Sha256\" = @Sha256, \"Md5\" = @Md5, \"KeyFrom\" = @KeyFrom, \"KeyTo\" = @KeyTo, \"State\" = 1 WHERE \"id\" = @Id;",
                AdvanceCursor: $"UPDATE gcap.\"StreamProgress\" SET \"LastConsumedId\" = @LastConsumedId, \"RecordLastChangedUtc\" = {PgNow} WHERE \"TableName\" = @TableName AND \"ServiceId\" = @ServiceId AND \"LastConsumedId\" <= @LastConsumedId;",
                LowerSkippedKeyMin: $"UPDATE gcap.\"PublishedTable\" SET \"SkippedKeyMin\" = CASE WHEN \"SkippedKeyMin\" IS NULL OR \"SkippedKeyMin\" > @SkippedKeyMin THEN @SkippedKeyMin ELSE \"SkippedKeyMin\" END, \"RecordLastChangedUtc\" = {PgNow} WHERE \"TableName\" = @TableName;",
                SetLastAppliedLogNumber: $"UPDATE gcap.\"PublisherInstance\" SET \"LastAppliedLogNumber\" = @LogNumber, \"RecordLastChangedUtc\" = {PgNow} WHERE \"id\" = 1;",
                DeletePendingFiles: "DELETE FROM gcap.\"PendingFile\" WHERE \"CycleNumber\" = @CycleNumber;",
                DeletePendingCycle: "DELETE FROM gcap.\"PendingCycle\" WHERE \"CycleNumber\" = @CycleNumber;",
                RecordPendingGeneration: $"UPDATE gcap.\"PublisherInstance\" SET \"PendingGeneration\" = @Generation, \"PendingGenerationToken\" = @Token, \"PendingGenerationReason\" = @Reason, \"RecordLastChangedUtc\" = {PgNow} WHERE \"id\" = 1;",
                ClearPendingGeneration: $"UPDATE gcap.\"PublisherInstance\" SET \"PendingGeneration\" = NULL, \"PendingGenerationToken\" = NULL, \"PendingGenerationReason\" = NULL, \"RecordLastChangedUtc\" = {PgNow} WHERE \"id\" = 1;",
                CompleteGenerationStart: $"UPDATE gcap.\"PublisherInstance\" SET \"DestinationId\" = @DestinationId, \"SourceName\" = @SourceName, \"ClearFingerprintUtc\" = @ClearFingerprintUtc, \"LastAppliedLogNumber\" = @LastAppliedLogNumber, \"ResetPending\" = false, \"PendingGeneration\" = NULL, \"PendingGenerationToken\" = NULL, \"PendingGenerationReason\" = NULL, \"RecordLastChangedUtc\" = {PgNow} WHERE \"id\" = 1 AND \"PendingGeneration\" = @Generation;",
                AbandonUnfinishedRuns: $"UPDATE gcap.\"ExportRun\" SET \"State\" = 3, \"CompletedUtc\" = {PgNow} WHERE \"State\" IN (0, 1);",
                DeleteCoveredSummaries: "DELETE FROM gcap.\"PurgeSummary\" WHERE \"TableName\" = @TableName AND \"ServiceId\" = @ServiceId AND (@KeyFrom IS NULL OR \"KeyMin\" IS NULL OR \"KeyMin\" >= @KeyFrom);",
                RecordClearFingerprint: $"UPDATE gcap.\"PublisherInstance\" SET \"ClearFingerprintUtc\" = @ClearFingerprintUtc, \"RecordLastChangedUtc\" = {PgNow} WHERE \"id\" = 1;",
                ReadWriterStatuses: "SELECT \"ServiceId\", \"MachineName\", \"Enabled\", \"LastTrackingUtc\", \"HeartbeatUtc\", \"StoppedUtc\", \"StartedUtc\" FROM gcap.\"WriterStatus\";",
                ReadUnfinishedRuns: $"SELECT {RunColumns} FROM gcap.\"ExportRun\" WHERE \"State\" IN (0, 1);",
                ReadLastRunNumbers: "SELECT \"TableName\", MAX(\"RunNumber\") AS \"RunNumber\" FROM gcap.\"ExportRun\" GROUP BY \"TableName\";",
                ReadLastRunNumber: "SELECT MAX(\"RunNumber\") FROM gcap.\"ExportRun\" WHERE \"TableName\" = @TableName;",
                InsertRun: $"INSERT INTO gcap.\"ExportRun\" ({RunColumns}) VALUES (@TableName, @RunNumber, @Kind, @Reason, @RequestId, @Generation, @PositionTag, @CutoffFrom, @KeyMin, @KeyMax, @StampMin, @StampMax, @NextPeriodStart, NULL, 1, 0, 0, {PgNow}, NULL, @GapDetail);",
                ApplyRunEffect: $"UPDATE gcap.\"ExportRun\" SET \"State\" = @State, \"ResumeAfter\" = @ResumeAfter, \"NextChunkNumber\" = @NextChunkNumber, \"NextPeriodStart\" = @NextPeriodStart, \"RecordsWritten\" = @RecordsWritten, \"PositionTag\" = @PositionTag, \"CompletedUtc\" = CASE WHEN @State = 2 THEN {PgNow} ELSE NULL END " +
                    "WHERE \"TableName\" = @TableName AND \"RunNumber\" = @RunNumber AND \"State\" IN (0, 1) AND \"NextChunkNumber\" <= @NextChunkNumber AND \"RecordsWritten\" <= @RecordsWritten " +
                    "AND (\"NextPeriodStart\" IS NULL OR \"NextPeriodStart\" <= @NextPeriodStart) AND (\"PositionTag\" = @PositionTag OR (\"PositionTag\" = 0 AND \"Reason\" = @WriterGapReason));",
                ReadPublishedTables: "SELECT \"TableName\", \"Enabled\", \"EnabledChangedUtc\", \"SkippedKeyMin\", \"LastSnapshotStartedUtc\" FROM gcap.\"PublishedTable\";",
                EnsurePublishedTable: $"INSERT INTO gcap.\"PublishedTable\" (\"TableName\", \"Enabled\", \"EnabledChangedUtc\", \"RecordLastChangedUtc\") VALUES (@TableName, @Enabled, {PgNow}, {PgNow}) ON CONFLICT (\"TableName\") DO NOTHING;",
                RaiseLastSnapshotStarted: $"UPDATE gcap.\"PublishedTable\" SET \"LastSnapshotStartedUtc\" = CASE WHEN \"LastSnapshotStartedUtc\" IS NULL OR \"LastSnapshotStartedUtc\" < @StartedUtc THEN @StartedUtc ELSE \"LastSnapshotStartedUtc\" END, \"RecordLastChangedUtc\" = {PgNow} WHERE \"TableName\" = @TableName;",
                ReadPurgeSummaries: "SELECT \"id\", \"TableName\", \"ServiceId\", \"FirstManifestId\", \"LastManifestId\", \"BatchCount\", \"RecordCountTotal\", \"StampMin\", \"StampMax\", \"KeyMin\", \"KeyMax\", \"KeyRanges\" FROM gcap.\"PurgeSummary\" ORDER BY \"id\";",
                DeleteSummary: "DELETE FROM gcap.\"PurgeSummary\" WHERE \"id\" = @Id;",
                ReadWriterGaps: "SELECT \"id\", \"ServiceId\", \"TableName\", \"MachineName\", \"AnnouncedUtc\", \"UnannouncedUtc\" FROM gcap.\"WriterGap\" ORDER BY \"id\";",
                DeleteWriterGap: "DELETE FROM gcap.\"WriterGap\" WHERE \"id\" = @Id;",
                ReadWriterGapRepairs: $"SELECT {RunColumns} FROM gcap.\"ExportRun\" WHERE \"Kind\" = 3 AND \"Reason\" = @WriterGapReason AND \"Generation\" = @Generation;",
                ChangeOpenRepairBounds: "UPDATE gcap.\"ExportRun\" SET \"StampMin\" = @StampMin, \"KeyMin\" = @KeyMin, \"StampMax\" = @StampMax, \"KeyMax\" = @KeyMax, \"GapDetail\" = @GapDetail " +
                    "WHERE \"TableName\" = @TableName AND \"RunNumber\" = @RunNumber AND \"Kind\" = 3 AND \"Reason\" = @WriterGapReason AND \"State\" = 0 AND \"PositionTag\" = 0 AND \"StampMax\" IS NULL " +
                    "AND \"StampMin\" >= @StampMin AND ((\"KeyMin\" IS NULL AND @KeyMin IS NULL) OR \"KeyMin\" >= @KeyMin);",
                AbandonRun: $"UPDATE gcap.\"ExportRun\" SET \"State\" = 3, \"CompletedUtc\" = {PgNow} WHERE \"TableName\" = @TableName AND \"RunNumber\" = @RunNumber AND \"State\" IN (0, 1);",
                CountUnfinishedRuns: "SELECT COUNT(*) FROM gcap.\"ExportRun\" WHERE \"TableName\" = @TableName AND \"State\" IN (0, 1);",
                SwitchTableOff: $"UPDATE gcap.\"PublishedTable\" SET \"Enabled\" = false, \"EnabledChangedUtc\" = {PgNow}, \"SkippedKeyMin\" = CASE WHEN @KeyNotRead IS NOT NULL AND (\"SkippedKeyMin\" IS NULL OR \"SkippedKeyMin\" > @KeyNotRead) THEN @KeyNotRead ELSE \"SkippedKeyMin\" END, \"RecordLastChangedUtc\" = {PgNow} " +
                    "WHERE \"TableName\" = @TableName AND \"Enabled\" = true;",
                SwitchTableOn: $"UPDATE gcap.\"PublishedTable\" SET \"Enabled\" = true, \"EnabledChangedUtc\" = {PgNow}, \"SkippedKeyMin\" = NULL, \"RecordLastChangedUtc\" = {PgNow} " +
                    "WHERE \"TableName\" = @TableName AND \"Enabled\" = false AND ((\"SkippedKeyMin\" IS NULL AND @SkippedKeyMin IS NULL) OR \"SkippedKeyMin\" = @SkippedKeyMin);",
                SetTableSwitch: $"UPDATE gcap.\"PublishedTable\" SET \"EnabledChangedUtc\" = CASE WHEN \"Enabled\" <> @Enabled THEN {PgNow} ELSE \"EnabledChangedUtc\" END, \"Enabled\" = @Enabled, " +
                    $"\"SkippedKeyMin\" = CASE WHEN @Enabled THEN NULL ELSE \"SkippedKeyMin\" END, \"RecordLastChangedUtc\" = {PgNow} WHERE \"TableName\" = @TableName;",
                RecordReexportRequest: $"UPDATE gcap.\"PublisherInstance\" SET \"LastReexportRequestId\" = @RequestId, \"RecordLastChangedUtc\" = {PgNow} " +
                    "WHERE \"id\" = 1 AND (\"LastReexportRequestId\" IS NULL OR \"LastReexportRequestId\" <> @RequestId);",
                DeleteWriterStatus: "DELETE FROM gcap.\"WriterStatus\" WHERE \"ServiceId\" = @ServiceId AND \"MachineName\" = @MachineName AND \"HeartbeatUtc\" = @HeartbeatUtc;");

            static readonly Statements SqlServer = new(
                ReadInstance: "SELECT [InstanceId], [DestinationId], [SourceName], [ClearFingerprintUtc], [PendingGeneration], [PendingGenerationToken], [PendingGenerationReason], [ResetPending], [LastResetUtc], [LastReexportRequestId], [LastAppliedLogNumber] FROM [gcap].[PublisherInstance] WHERE [id] = 1;",
                ReadStreamProgress: "SELECT [TableName], [ServiceId], [LastConsumedId] FROM [gcap].[StreamProgress];",
                EnsureStreamProgress: $"IF NOT EXISTS (SELECT 1 FROM [gcap].[StreamProgress] WHERE [TableName] = @TableName AND [ServiceId] = @ServiceId) INSERT INTO [gcap].[StreamProgress] ([TableName], [ServiceId], [LastConsumedId], [RecordLastChangedUtc]) VALUES (@TableName, @ServiceId, 0, {MsNow});",
                ReadPendingCycles: "SELECT [CycleNumber], [CycleId], [LogNumber], [Generation], [GenerationToken], [ExpectedMarkerVersion], [Effects], [LogEvents] FROM [gcap].[PendingCycle] ORDER BY [CycleNumber];",
                ReadPendingFiles: $"SELECT {MsFileColumns} FROM [gcap].[PendingFile] ORDER BY [id];",
                CountPendingCycles: "SELECT CONVERT(bigint, COUNT(*)) FROM [gcap].[PendingCycle];",
                InsertPendingCycle: "INSERT INTO [gcap].[PendingCycle] ([CycleNumber], [CycleId], [LogNumber], [Generation], [GenerationToken], [ExpectedMarkerVersion], [Effects], [LogEvents]) VALUES (@CycleNumber, @CycleId, @LogNumber, @Generation, @GenerationToken, @ExpectedMarkerVersion, @Effects, @LogEvents);",
                InsertPendingFile: $"INSERT INTO [gcap].[PendingFile] ({MsInsertFileColumns}) OUTPUT INSERTED.[id] VALUES ({InsertFileValues});",
                MarkFileWritten: "UPDATE [gcap].[PendingFile] SET [State] = 2 WHERE [id] = @Id; SELECT @@ROWCOUNT;",
                UpdateRebuiltFile: "UPDATE [gcap].[PendingFile] SET [RecordCount] = @RecordCount, [ByteSize] = @ByteSize, [Sha256] = @Sha256, [Md5] = @Md5, [KeyFrom] = @KeyFrom, [KeyTo] = @KeyTo, [State] = 1 WHERE [id] = @Id; SELECT @@ROWCOUNT;",
                AdvanceCursor: $"UPDATE [gcap].[StreamProgress] SET [LastConsumedId] = @LastConsumedId, [RecordLastChangedUtc] = {MsNow} WHERE [TableName] = @TableName AND [ServiceId] = @ServiceId AND [LastConsumedId] <= @LastConsumedId; SELECT @@ROWCOUNT;",
                LowerSkippedKeyMin: $"UPDATE [gcap].[PublishedTable] SET [SkippedKeyMin] = CASE WHEN [SkippedKeyMin] IS NULL OR [SkippedKeyMin] > @SkippedKeyMin THEN @SkippedKeyMin ELSE [SkippedKeyMin] END, [RecordLastChangedUtc] = {MsNow} WHERE [TableName] = @TableName; SELECT @@ROWCOUNT;",
                SetLastAppliedLogNumber: $"UPDATE [gcap].[PublisherInstance] SET [LastAppliedLogNumber] = @LogNumber, [RecordLastChangedUtc] = {MsNow} WHERE [id] = 1;",
                DeletePendingFiles: "DELETE FROM [gcap].[PendingFile] WHERE [CycleNumber] = @CycleNumber;",
                DeletePendingCycle: "DELETE FROM [gcap].[PendingCycle] WHERE [CycleNumber] = @CycleNumber; SELECT @@ROWCOUNT;",
                RecordPendingGeneration: $"UPDATE [gcap].[PublisherInstance] SET [PendingGeneration] = @Generation, [PendingGenerationToken] = @Token, [PendingGenerationReason] = @Reason, [RecordLastChangedUtc] = {MsNow} WHERE [id] = 1; SELECT @@ROWCOUNT;",
                ClearPendingGeneration: $"UPDATE [gcap].[PublisherInstance] SET [PendingGeneration] = NULL, [PendingGenerationToken] = NULL, [PendingGenerationReason] = NULL, [RecordLastChangedUtc] = {MsNow} WHERE [id] = 1; SELECT @@ROWCOUNT;",
                CompleteGenerationStart: $"UPDATE [gcap].[PublisherInstance] SET [DestinationId] = @DestinationId, [SourceName] = @SourceName, [ClearFingerprintUtc] = @ClearFingerprintUtc, [LastAppliedLogNumber] = @LastAppliedLogNumber, [ResetPending] = 0, [PendingGeneration] = NULL, [PendingGenerationToken] = NULL, [PendingGenerationReason] = NULL, [RecordLastChangedUtc] = {MsNow} WHERE [id] = 1 AND [PendingGeneration] = @Generation; SELECT @@ROWCOUNT;",
                AbandonUnfinishedRuns: $"UPDATE [gcap].[ExportRun] SET [State] = 3, [CompletedUtc] = {MsNow} WHERE [State] IN (0, 1);",
                DeleteCoveredSummaries: "DELETE FROM [gcap].[PurgeSummary] WHERE [TableName] = @TableName AND [ServiceId] = @ServiceId AND (@KeyFrom IS NULL OR [KeyMin] IS NULL OR [KeyMin] >= @KeyFrom);",
                RecordClearFingerprint: $"UPDATE [gcap].[PublisherInstance] SET [ClearFingerprintUtc] = @ClearFingerprintUtc, [RecordLastChangedUtc] = {MsNow} WHERE [id] = 1; SELECT @@ROWCOUNT;",
                ReadWriterStatuses: "SELECT [ServiceId], [MachineName], [Enabled], [LastTrackingUtc], [HeartbeatUtc], [StoppedUtc], [StartedUtc] FROM [gcap].[WriterStatus];",
                ReadUnfinishedRuns: $"SELECT {MsRunColumns} FROM [gcap].[ExportRun] WHERE [State] IN (0, 1);",
                ReadLastRunNumbers: "SELECT [TableName], MAX([RunNumber]) AS [RunNumber] FROM [gcap].[ExportRun] GROUP BY [TableName];",
                ReadLastRunNumber: "SELECT MAX([RunNumber]) FROM [gcap].[ExportRun] WHERE [TableName] = @TableName;",
                InsertRun: $"INSERT INTO [gcap].[ExportRun] ({MsRunColumns}) VALUES (@TableName, @RunNumber, @Kind, @Reason, @RequestId, @Generation, @PositionTag, @CutoffFrom, @KeyMin, @KeyMax, @StampMin, @StampMax, @NextPeriodStart, NULL, 1, 0, 0, {MsNow}, NULL, @GapDetail);",
                ApplyRunEffect: $"UPDATE [gcap].[ExportRun] SET [State] = @State, [ResumeAfter] = @ResumeAfter, [NextChunkNumber] = @NextChunkNumber, [NextPeriodStart] = @NextPeriodStart, [RecordsWritten] = @RecordsWritten, [PositionTag] = @PositionTag, [CompletedUtc] = CASE WHEN @State = 2 THEN {MsNow} ELSE NULL END " +
                    "WHERE [TableName] = @TableName AND [RunNumber] = @RunNumber AND [State] IN (0, 1) AND [NextChunkNumber] <= @NextChunkNumber AND [RecordsWritten] <= @RecordsWritten " +
                    "AND ([NextPeriodStart] IS NULL OR [NextPeriodStart] <= @NextPeriodStart) AND ([PositionTag] = @PositionTag OR ([PositionTag] = 0 AND [Reason] = @WriterGapReason)); SELECT @@ROWCOUNT;",
                ReadPublishedTables: "SELECT [TableName], [Enabled], [EnabledChangedUtc], [SkippedKeyMin], [LastSnapshotStartedUtc] FROM [gcap].[PublishedTable];",
                EnsurePublishedTable: $"IF NOT EXISTS (SELECT 1 FROM [gcap].[PublishedTable] WHERE [TableName] = @TableName) INSERT INTO [gcap].[PublishedTable] ([TableName], [Enabled], [EnabledChangedUtc], [RecordLastChangedUtc]) VALUES (@TableName, @Enabled, {MsNow}, {MsNow});",
                RaiseLastSnapshotStarted: $"UPDATE [gcap].[PublishedTable] SET [LastSnapshotStartedUtc] = CASE WHEN [LastSnapshotStartedUtc] IS NULL OR [LastSnapshotStartedUtc] < @StartedUtc THEN @StartedUtc ELSE [LastSnapshotStartedUtc] END, [RecordLastChangedUtc] = {MsNow} WHERE [TableName] = @TableName; SELECT @@ROWCOUNT;",
                ReadPurgeSummaries: "SELECT [id], [TableName], [ServiceId], [FirstManifestId], [LastManifestId], [BatchCount], [RecordCountTotal], [StampMin], [StampMax], [KeyMin], [KeyMax], [KeyRanges] FROM [gcap].[PurgeSummary] ORDER BY [id];",
                DeleteSummary: "DELETE FROM [gcap].[PurgeSummary] WHERE [id] = @Id; SELECT @@ROWCOUNT;",
                ReadWriterGaps: "SELECT [id], [ServiceId], [TableName], [MachineName], [AnnouncedUtc], [UnannouncedUtc] FROM [gcap].[WriterGap] ORDER BY [id];",
                DeleteWriterGap: "DELETE FROM [gcap].[WriterGap] WHERE [id] = @Id; SELECT @@ROWCOUNT;",
                ReadWriterGapRepairs: $"SELECT {MsRunColumns} FROM [gcap].[ExportRun] WHERE [Kind] = 3 AND [Reason] = @WriterGapReason AND [Generation] = @Generation;",
                ChangeOpenRepairBounds: "UPDATE [gcap].[ExportRun] SET [StampMin] = @StampMin, [KeyMin] = @KeyMin, [StampMax] = @StampMax, [KeyMax] = @KeyMax, [GapDetail] = @GapDetail " +
                    "WHERE [TableName] = @TableName AND [RunNumber] = @RunNumber AND [Kind] = 3 AND [Reason] = @WriterGapReason AND [State] = 0 AND [PositionTag] = 0 AND [StampMax] IS NULL " +
                    "AND [StampMin] >= @StampMin AND (([KeyMin] IS NULL AND @KeyMin IS NULL) OR [KeyMin] >= @KeyMin); SELECT @@ROWCOUNT;",
                AbandonRun: $"UPDATE [gcap].[ExportRun] SET [State] = 3, [CompletedUtc] = {MsNow} WHERE [TableName] = @TableName AND [RunNumber] = @RunNumber AND [State] IN (0, 1); SELECT @@ROWCOUNT;",
                CountUnfinishedRuns: "SELECT CONVERT(bigint, COUNT(*)) FROM [gcap].[ExportRun] WHERE [TableName] = @TableName AND [State] IN (0, 1);",
                SwitchTableOff: $"UPDATE [gcap].[PublishedTable] SET [Enabled] = 0, [EnabledChangedUtc] = {MsNow}, [SkippedKeyMin] = CASE WHEN @KeyNotRead IS NOT NULL AND ([SkippedKeyMin] IS NULL OR [SkippedKeyMin] > @KeyNotRead) THEN @KeyNotRead ELSE [SkippedKeyMin] END, [RecordLastChangedUtc] = {MsNow} " +
                    "WHERE [TableName] = @TableName AND [Enabled] = 1; SELECT @@ROWCOUNT;",
                SwitchTableOn: $"UPDATE [gcap].[PublishedTable] SET [Enabled] = 1, [EnabledChangedUtc] = {MsNow}, [SkippedKeyMin] = NULL, [RecordLastChangedUtc] = {MsNow} " +
                    "WHERE [TableName] = @TableName AND [Enabled] = 0 AND (([SkippedKeyMin] IS NULL AND @SkippedKeyMin IS NULL) OR [SkippedKeyMin] = @SkippedKeyMin); SELECT @@ROWCOUNT;",
                SetTableSwitch: $"UPDATE [gcap].[PublishedTable] SET [EnabledChangedUtc] = CASE WHEN [Enabled] <> @Enabled THEN {MsNow} ELSE [EnabledChangedUtc] END, [Enabled] = @Enabled, " +
                    $"[SkippedKeyMin] = CASE WHEN @Enabled = 1 THEN NULL ELSE [SkippedKeyMin] END, [RecordLastChangedUtc] = {MsNow} WHERE [TableName] = @TableName;",
                RecordReexportRequest: $"UPDATE [gcap].[PublisherInstance] SET [LastReexportRequestId] = @RequestId, [RecordLastChangedUtc] = {MsNow} " +
                    "WHERE [id] = 1 AND ([LastReexportRequestId] IS NULL OR [LastReexportRequestId] <> @RequestId); SELECT @@ROWCOUNT;",
                DeleteWriterStatus: "DELETE FROM [gcap].[WriterStatus] WHERE [ServiceId] = @ServiceId AND [MachineName] = @MachineName AND [HeartbeatUtc] = @HeartbeatUtc; SELECT @@ROWCOUNT;");
        }
    }
}
