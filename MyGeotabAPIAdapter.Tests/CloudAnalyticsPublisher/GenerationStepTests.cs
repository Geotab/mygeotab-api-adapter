using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Startup;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using MyGeotabAPIAdapter.Database;
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Start-up steps 9 to 11 on each destination, against <c>gcap</c> in memory. A generation's start (the first publish,
    /// a reset, a confirmed stop and ask, and one whose findings concern a pending cycle), crashed after any of its writes
    /// and run again by a fresh publisher, ends with one reservation, a run number in it for every table, and <c>gcap</c>
    /// recording it with the first start's runs once, under those numbers. Also: the probe of a
    /// pending cycle's names, the adopted cursors, a cleared intent and a discarded cycle, each once even after a crash,
    /// and the refusals that come before any write.
    /// </summary>
    public sealed class GenerationStepTests : IDisposable
    {
        const string Source = "demo_fleet";
        const string PublisherVersion = "5.3.0.0";
        static readonly Guid InstanceId = Guid.Parse("0f8e7d6c-5b4a-4392-8170-6f5e4d3c2b1a");
        static readonly DateTime Stamp = new(2026, 10, 22, 9, 0, 0, DateTimeKind.Utc);
        static readonly DateTime OldestVersionRow = new(2026, 1, 5, 10, 30, 0, DateTimeKind.Utc);
        readonly string root = Path.Combine(Path.GetTempPath(), "gcap-generation-tests", Guid.NewGuid().ToString("N"));
        readonly ObservableTimeProvider clock = new();

        static CancellationToken Token => TestContext.Current.CancellationToken;

        public void Dispose()
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }

        public static TheoryData<string> Destinations => new("Local", "S3", "AdlsGen2");

        public static TheoryData<string, string> Starts
        {
            get
            {
                var data = new TheoryData<string, string>();
                foreach (var kind in new[] { "Local", "S3", "AdlsGen2" })
                {
                    foreach (var scenario in new[] { "first publish", "reset", "confirmed", "confirmed conflict" })
                    {
                        data.Add(kind, scenario);
                    }
                }
                return data;
            }
        }

        /// <summary>
        /// What outlives a crash: <c>gcap</c>, the adapter's rows and the destination.
        /// </summary>
        sealed class World
        {
            public InMemoryPublisherState State { get; } = new(InstanceId);

            public InMemorySourceState Source { get; } = new() { OldestVersionRowUtc = OldestVersionRow };

            public IDestination Destination { get; init; }

            public string Setting { get; set; }

            /// <summary>What a start's first start registers: nothing by default.</summary>
            public FirstStartSettings FirstStart { get; set; } = new([], ExportStart.None);

            public long MarkerVersionBefore { get; set; }
        }

        /// <summary>
        /// What a start builds; dropped at a crash.
        /// </summary>
        sealed record Publisher(GenerationStep Step, TestCycleFaults Faults, SimulatedPendingCycleFinisher Finisher, GenerationCheckReader Reader);

        World CreateWorld(string kind, Func<IDestination, IDestination> wrap = null)
        {
            IDestination destination = kind switch
            {
                "Local" => new LocalDestination(Path.Combine(root, Guid.NewGuid().ToString("N")), LocalFileSystems.ForCurrentPlatform(), TimeProvider.System),
                "S3" => CreateS3(),
                "AdlsGen2" => new FakeAdlsGen2("gcapfakeaccount", "analytics").Destination("geotab/analytics"),
                _ => throw new ArgumentOutOfRangeException(nameof(kind)),
            };
            var world = new World { Destination = wrap == null ? destination : wrap(destination) };
            // Every copy of the adapter announced its last tracking writes: the seam's precondition holds.
            foreach (var service in SeamPrecondition.ServiceIds)
            {
                world.Source.TrackingRows.Add(new TrackingRow(service, "ADAPTER-1", Stamp));
                world.State.AddWriterStatus(new WriterStatusRow(service, "ADAPTER-1", true, Stamp, Stamp, null, Stamp));
            }
            return world;

            static IDestination CreateS3()
            {
                var store = new FakeS3("amzn-s3-demo-gcap-generation-tests", "us-east-2");
                return new S3Destination(store.Client(), store.Bucket, "geotab/analytics", TimeProvider.System);
            }
        }

        MarkerStore Markers(World world) => new(world.Destination, PublisherVersion, clock);

        Publisher Start(World world)
        {
            var faults = new TestCycleFaults();
            var markers = Markers(world);
            var reader = new GenerationCheckReader(world.State, world.State, world.Source, markers, world.Destination);
            var starter = new GenerationStarter(world.State, markers, new SeamPrecondition(world.Source, world.State), new FirstStartPlanner(world.State, world.State, world.Source, world.FirstStart, clock), faults, clock, Source);
            var finisher = new SimulatedPendingCycleFinisher(markers, world.State);
            return new Publisher(new GenerationStep(reader, starter, finisher, world.State, faults, Source, world.Setting), faults, finisher, reader);
        }

        async Task<GenerationDecision> DecideAsync(World world) => GenerationChecks.Evaluate(await Start(world).Reader.ReadAsync(Source, world.Setting, Token));

        static MarkerContent Published() => MarkerContentTests.Sample() with { AnnouncedCycleId = null, AnnouncedLogNumber = null };

        // gcap of the database that wrote the marker, between cycles.
        static PublisherInstanceRow Gcap(MarkerRead marker) => new(InstanceId, marker.Content.DestinationId, Source, OldestVersionRow, null, null, null, false, null, null, marker.Content.LogNumber);

        async Task<MarkerRead> PublishedMarkerAsync(World world, MarkerContent content)
        {
            var marker = await Markers(world).CreateAsync(content, Token);
            world.MarkerVersionBefore = marker.Content.Version;
            world.State.SetIssuedIdentity(900);
            return marker;
        }

        static async Task SetCursorsAsync(World world, params (string Table, long Cursor)[] cursors)
        {
            await world.State.EnsureStreamProgressAsync(cursors.Select(cursor => GcapStreamCatalog.GetByTableName(cursor.Table)).ToList(), Token);
            var effects = cursors.Select(cursor => new StreamEffect(cursor.Table, GcapStreamCatalog.GetByTableName(cursor.Table).ServiceId, new ManifestFingerprint(cursor.Cursor, Stamp, Stamp, 1))).ToList();
            await world.State.ApplyEffectsAsync(new CycleEffects(effects, []), Token);
        }

        // The sample marker's positions.
        static Task SetMarkersCursorsAsync(World world) => SetCursorsAsync(world, ("LogRecords2", 811), ("StatusData2", 812));

        async Task<World> SeedAsync(string kind, string scenario)
        {
            var world = CreateWorld(kind);
            // A first start of a partitioned, a reference and a class S table, beside an earlier generation's unfinished run.
            world.FirstStart = new FirstStartSettings(["LogRecords2", "Devices2", "DeviceStatusInfo2"], ExportStart.All);
            world.Source.PartitionBoundaries["LogRecords2"] = [new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2025, 2, 1, 0, 0, 0, DateTimeKind.Utc)];
            world.Source.LowestKey = _ => new DateTime(2024, 12, 20, 6, 0, 0, DateTimeKind.Utc);
            world.State.AddExportRun(new ExportRunRow("Devices2", 6, RunKind.Snapshot, RunReasons.Interval, null, 20261001000000, 6, null, null, null, null, null, null, null, 1, 0, RunState.Running, Stamp, null));
            switch (scenario)
            {
                case "first publish":
                    break;
                case "reset":
                {
                    // The reset emptied the progress and the fingerprint, and the adapter's next start wrote a new first
                    // version row.
                    var marker = await PublishedMarkerAsync(world, Published());
                    world.State.Instance = Gcap(marker) with { ResetPending = true, ClearFingerprintUtc = null };
                    world.Source.OldestVersionRowUtc = new DateTime(2026, 10, 22, 8, 0, 0, DateTimeKind.Utc);
                    break;
                }
                case "confirmed":
                {
                    var marker = await PublishedMarkerAsync(world, Published() with { Source = "old_fleet" });
                    world.State.Instance = Gcap(marker);
                    await SetMarkersCursorsAsync(world);
                    world.Setting = await AskedCodeAsync(world, GenerationFindings.SourceDiffers);
                    break;
                }
                case "confirmed conflict":
                {
                    // Another writer took this database's pending cycle's log number.
                    var marker = await PublishedMarkerAsync(world, Published());
                    world.State.Instance = Gcap(marker) with { LastAppliedLogNumber = marker.Content.LogNumber - 1 };
                    await SetMarkersCursorsAsync(world);
                    await world.State.RecordCycleAsync(new PendingCycleRow(41, Guid.NewGuid(), marker.Content.LogNumber, marker.Content.Generation, marker.Content.GenerationToken, "\"before\"", CycleEffects.None.ToJson(), "[]"), [], Token);
                    world.Setting = await AskedCodeAsync(world, GenerationFindings.LogNumberTaken);
                    break;
                }
                default:
                    throw new ArgumentOutOfRangeException(nameof(scenario));
            }
            return world;
        }

        async Task<string> AskedCodeAsync(World world, string kind)
        {
            var decision = await DecideAsync(world);
            Assert.Equal(GenerationDecisionKind.StopAndAsk, decision.Kind);
            Assert.Equal([kind], decision.Findings.Select(finding => finding.Kind));

            // Without the code a start refuses, says how to go on, and writes nothing.
            var refusing = Start(world);
            var refusal = await Assert.ThrowsAsync<StartupRefusedException>(() => refusing.Step.RunAsync(Token));
            Assert.Contains($"set OverrideSettings:ConfirmNewGeneration to {decision.ConfirmationCode} and restart", refusal.Message);
            Assert.Contains("If the settings point at the wrong adapter database or the wrong destination", refusal.Message);
            Assert.Empty(refusing.Faults.Points);
            Assert.Null(world.State.Instance.PendingGeneration);
            return decision.ConfirmationCode;
        }

        static string Reason(string scenario) => scenario switch
        {
            "first publish" => GenerationChecks.FirstPublishReason,
            "reset" => GenerationChecks.ResetReason,
            _ => GenerationChecks.ConfirmedReason,
        };

        // The clock (2026-10-14 12:00) is behind the sample marker's generation, so a new one is that plus one.
        static long Generation(string scenario) => scenario == "first publish" ? 20261014120000 : MarkerContentTests.Sample().Generation + 1;

        async Task AssertStartedAsync(World world, string scenario)
        {
            var content = (await Markers(world).ReadAsync(Token)).Content;
            Assert.Equal(Generation(scenario), content.Generation);
            Assert.True(GenerationTokens.IsValid(content.GenerationToken));
            Assert.Equal(Reason(scenario), content.GenerationReason);
            // One reservation, whatever crashed.
            Assert.Equal(world.MarkerVersionBefore + 1, content.Version);
            Assert.Equal(InstanceId, content.InstanceId);
            Assert.Equal(Source, content.Source);
            Assert.True(content.OwesGenerationStarted);
            Assert.Null(content.AnnouncedCycleId);
            Assert.Empty(content.Streams);
            Assert.Null(content.MaxPosition);
            Assert.All(content.Runs.Values, runs => Assert.Null(runs.MaxTag));

            var instance = world.State.Instance;
            Assert.Equal(content.DestinationId, instance.DestinationId);
            Assert.Equal(Source, instance.SourceName);
            Assert.Equal(world.Source.OldestVersionRowUtc, instance.ClearFingerprintUtc);
            Assert.Equal(content.LogNumber, instance.LastAppliedLogNumber);
            Assert.Null(instance.PendingGeneration);
            Assert.Null(instance.PendingGenerationToken);
            Assert.False(instance.ResetPending);
            Assert.Empty((await world.State.ReadPendingAsync(Token)).Cycles);

            // A number for every table, switched on or not, above the marker's and gcap's; the first start's runs once,
            // under the marker's numbers; the earlier generation's run abandoned; no number twice.
            Assert.Equal(TableDeclarations.All.Select(table => table.TableName).Order(StringComparer.Ordinal), content.Runs.Keys.Order(StringComparer.Ordinal));
            Assert.True(content.Runs["Devices2"].LastRunNumber > 6);
            var runs = world.State.ExportRuns;
            Assert.Equal(runs.Count, runs.DistinctBy(run => (run.TableName, run.RunNumber)).Count());
            Assert.Equal(RunState.Abandoned, runs.Single(run => run.Generation != content.Generation).State);
            var first = runs.Where(run => run.Generation == content.Generation).ToList();
            Assert.Equal([("LogRecords2", RunKind.Export), ("Devices2", RunKind.Snapshot), ("DeviceStatusInfo2", RunKind.Snapshot)], first.Select(run => (run.TableName, run.Kind)));
            Assert.All(first, run => Assert.Equal((content.Runs[run.TableName].LastRunNumber, RunState.Registered, RunReasons.FirstStart), (run.RunNumber, run.State, run.Reason)));
            Assert.Equal(new DateTime(2024, 12, 20), first[0].NextPeriodStart);

            // The next start carries on, registering nothing, and a confirmation code left in the settings is spent.
            var next = await Start(world).Step.RunAsync(Token);
            Assert.Equal(GenerationDecisionKind.CarryOn, next.Decision.Kind);
            Assert.Empty(next.Decision.Findings);
            Assert.Equal(world.Setting == null ? ConfirmationState.NotSet : ConfirmationState.Removable, next.Decision.Confirmation);
            Assert.Equal(runs.Count, world.State.ExportRuns.Count);
        }

        [Theory]
        [MemberData(nameof(Starts))]
        public async Task AGenerationsStart_CrashedAfterAnyOfItsWrites_IsFinishedByTheNextStart(string kind, string scenario)
        {
            var clean = await SeedAsync(kind, scenario);
            var publisher = Start(clean);
            var result = await publisher.Step.RunAsync(Token);
            Assert.Equal(GenerationDecisionKind.StartGeneration, result.Decision.Kind);
            FaultPoint[] writes = scenario == "confirmed conflict"
                ? [FaultPoint.GenerationIntentRecorded, FaultPoint.GenerationReserved, FaultPoint.GenerationPendingCycleDiscarded, FaultPoint.GenerationStartCompleted]
                : [FaultPoint.GenerationIntentRecorded, FaultPoint.GenerationReserved, FaultPoint.GenerationStartCompleted];
            Assert.Equal(writes, publisher.Faults.Points);
            await AssertStartedAsync(clean, scenario);

            foreach (var point in writes)
            {
                var world = await SeedAsync(kind, scenario);
                var crashing = Start(world);
                crashing.Faults.CrashAt = point;
                Assert.Equal(point, (await Assert.ThrowsAsync<SimulatedCrashException>(() => crashing.Step.RunAsync(Token))).Point);

                await Start(world).Step.RunAsync(Token);
                await AssertStartedAsync(world, scenario);
            }
        }

        // A confirmed generation over one whose purge-summary repair of LogRecords2 hadn't read its keys from
        // 2025-01-10, with InitialExport:From a later date: the new generation's export of LogRecords2 reads from the
        // repair's key, the repair is abandoned, and the log says so beside the warning that rows before the date
        // aren't published again; the earlier generation's unfinished snapshot of Devices2 is listed.
        [Fact]
        public async Task AConfirmedGeneration_FoldsTheKeysAnAbandonedRepairHadntRead_IntoItsTablesExport_AndSaysSo()
        {
            var world = await SeedAsync("Local", "confirmed");
            world.FirstStart = world.FirstStart with { From = new ExportStart(ExportStartKind.Date, new DateOnly(2025, 2, 1)) };
            var keyMin = new DateTime(2025, 1, 10, 0, 0, 0, DateTimeKind.Utc);
            world.State.AddExportRun(new ExportRunRow("LogRecords2", 4, RunKind.Repair, RunReasons.PurgeSummary, null, Published().Generation, 811, null, keyMin, keyMin.AddDays(1), Stamp.AddDays(-40), Stamp.AddDays(-39), null, null, 1, 0, RunState.Registered, Stamp, null));
            using var capture = new LogLineCapture(typeof(GenerationStarter));

            var result = await Start(world).Step.RunAsync(Token);

            Assert.Equal(GenerationDecisionKind.StartGeneration, result.Decision.Kind);
            var generation = result.Marker.Content.Generation;
            Assert.Equal(Generation("confirmed"), generation);
            var runs = world.State.ExportRuns;
            Assert.Equal(RunState.Abandoned, runs.Single(run => run.TableName == "LogRecords2" && run.RunNumber == 4).State);
            var export = runs.Single(run => run.Generation == generation && run.TableName == "LogRecords2");
            Assert.Equal((RunKind.Export, RunReasons.FirstStart, (DateTime?)keyMin, (DateTime?)new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc)), (export.Kind, export.Reason, export.CutoffFrom, export.NextPeriodStart));

            var key = MarkerContent.FormatTime(keyMin);
            var lines = capture.Lines.Where(line => line.Contains($"Generation {generation} ", StringComparison.Ordinal)).ToList();
            Assert.Single(lines, line => line.StartsWith($"WARN|Generation {generation} starts", StringComparison.Ordinal) && line.Contains("InitialExport:From 2025-02-01", StringComparison.Ordinal));
            Assert.Contains($"WARN|Generation {generation} abandons unfinished run 4 of LogRecords2 (purge summary), which hadn't read its keys from {key}: LogRecords2's export under the new generation starts at or before {key}.", lines);
            Assert.Contains($"INFO|Generation {generation} also abandons unfinished run 6 of Devices2 (interval): its own first start's runs follow InitialExport:From.", lines);
            Assert.Single(lines, line => line.StartsWith($"INFO|Generation {generation} started", StringComparison.Ordinal) && line.EndsWith($"and reading again from {key} what 1 unfinished run hadn't read.", StringComparison.Ordinal));
        }

        // A new generation over an earlier one, with InitialExport:From a date or None, warns once that rows before its
        // cutoff aren't published again and keep the earlier generation's copies; under All it doesn't, nor after a
        // clear's reset, nor at a first publish, which has no earlier generation.
        [Theory]
        [InlineData("first publish", "2025-02-01", false)]
        [InlineData("first publish", "none", false)]
        [InlineData("reset", "2025-02-01", false)]
        [InlineData("reset", "none", false)]
        [InlineData("confirmed", "2025-02-01", true)]
        [InlineData("confirmed", "none", true)]
        [InlineData("confirmed", "all", false)]
        public async Task ANewGenerationOverAnEarlierOne_FromADateOrNone_WarnsOnceThatOlderRowsKeepTheEarlierCopies(string scenario, string scope, bool warns)
        {
            var world = await SeedAsync("Local", scenario);
            var from = scope switch
            {
                "all" => ExportStart.All,
                "none" => ExportStart.None,
                _ => new ExportStart(ExportStartKind.Date, DateOnly.Parse(scope, System.Globalization.CultureInfo.InvariantCulture)),
            };
            world.FirstStart = world.FirstStart with { From = from };
            using var capture = new LogLineCapture(typeof(GenerationStarter));

            var result = await Start(world).Step.RunAsync(Token);

            Assert.Equal(GenerationDecisionKind.StartGeneration, result.Decision.Kind);
            var warnings = capture.Lines.Where(line => line.StartsWith($"WARN|Generation {result.Marker.Content.Generation} starts", StringComparison.Ordinal)).ToList();
            if (warns == false)
            {
                Assert.Empty(warnings);
                return;
            }
            var warning = Assert.Single(warnings);
            Assert.Contains($"(reason 'confirmed') with PublisherSettings:InitialExport:From {from}:", warning);
            Assert.Contains(from == ExportStart.None ? "rows of the partitioned tables already in the database" : "rows of the partitioned tables dated before 2025-02-01", warning);
            Assert.Contains("apart from what the previous generation's stream, repairs and switch exports hadn't published yet, so the lake keeps the previous generation's copies of the rows it published.", warning);
            Assert.EndsWith("To publish everything again under a new generation, set InitialExport:From to All before confirming it.", warning);
        }

        // The earlier generation's first start or re-export of LogRecords2 hadn't read its keys from 2025-01-10 when a
        // confirmed generation abandons it, and isn't folded in: its unread rows below the new export's cutoff are
        // published by neither generation, and the start warns, naming the table, the key and the cutoff. So with
        // InitialExport:From moved to a later date, and to None with nothing skipped (no export at all); not under All,
        // which exports everything, nor when the run had read past the cutoff, nor under None when the table's export
        // starts at its skipped key below the run's.
        [Theory]
        [InlineData("2025-02-01", RunReasons.FirstStart, "2025-01-10", null, "2025-02-01")]
        [InlineData("2025-02-01", RunReasons.Reexport, "2025-01-10", null, "2025-02-01")]
        [InlineData("none", RunReasons.FirstStart, "2025-01-10", null, "nothing")]
        [InlineData("all", RunReasons.FirstStart, "2025-01-10", null, null)]
        [InlineData("2025-02-01", RunReasons.FirstStart, "2025-03-01", null, null)]
        [InlineData("none", RunReasons.FirstStart, "2025-01-10", "2025-01-05", null)]
        public async Task AnAbandonedFirstStartOrReexport_WhoseUnreadRowsNoGenerationPublishes_IsWarnedOf(string scope, string reason, string notRead, string skippedKey, string cutoff)
        {
            static DateTime Day(string day) => DateTime.SpecifyKind(DateTime.Parse(day, System.Globalization.CultureInfo.InvariantCulture), DateTimeKind.Utc);
            var world = await SeedAsync("Local", "confirmed");
            var from = scope switch
            {
                "all" => ExportStart.All,
                "none" => ExportStart.None,
                _ => new ExportStart(ExportStartKind.Date, DateOnly.Parse(scope, System.Globalization.CultureInfo.InvariantCulture)),
            };
            world.FirstStart = world.FirstStart with { From = from };
            if (skippedKey != null)
            {
                // Switched off under the earlier generation, and back on at this start.
                world.State.SetPublishedTable("LogRecords2", enabled: false, skippedKeyMin: Day(skippedKey));
            }
            var keyMin = Day(notRead);
            world.State.AddExportRun(new ExportRunRow("LogRecords2", 5, RunKind.Export, reason, reason == RunReasons.Reexport ? "request-7" : null, Published().Generation, 811, reason == RunReasons.Reexport ? Day("2024-06-01") : null, null, null, null, null, keyMin, null, 1, 0, RunState.Running, Stamp, null));
            using var capture = new LogLineCapture(typeof(GenerationStarter));

            var result = await Start(world).Step.RunAsync(Token);

            Assert.Equal(GenerationDecisionKind.StartGeneration, result.Decision.Kind);
            var generation = result.Marker.Content.Generation;
            Assert.Equal(RunState.Abandoned, world.State.ExportRuns.Single(run => run.TableName == "LogRecords2" && run.RunNumber == 5).State);
            var warnings = capture.Lines.Where(line => line.StartsWith($"WARN|Generation {generation} abandons unfinished run 5 of LogRecords2", StringComparison.Ordinal)).ToList();
            if (cutoff == null)
            {
                Assert.Empty(warnings);
                return;
            }
            var key = MarkerContent.FormatTime(keyMin);
            var exports = cutoff == "nothing"
                ? $"the new generation exports nothing of LogRecords2, so LogRecords2's rows keyed from {key} on"
                : $"the new generation exports LogRecords2 from {MarkerContent.FormatTime(Day(cutoff))}, so LogRecords2's rows keyed from {key} to before {MarkerContent.FormatTime(Day(cutoff))}";
            // A re-export's rows may be in the lake already, from the previous generation's stream or first start.
            var published = reason == RunReasons.Reexport ? "may not have been published by either generation" : "are published by neither generation";
            Assert.Equal(
                $"WARN|Generation {generation} abandons unfinished run 5 of LogRecords2 ({reason}), which hadn't read its keys from {key}; under InitialExport:From {from} {exports} {published}; request a re-export of LogRecords2 from {key} to publish them.",
                Assert.Single(warnings));
        }

        // The same abandoned run, with LogRecords2 switched off at the confirmed start: the new generation exports
        // nothing of it, so under a date or None, where switching it on later exports it from the date or not at all,
        // its unread rows are warned of too, with the advice to switch the table on before the re-export, which can't
        // name a switched-off table.
        [Theory]
        [InlineData("2025-02-01", RunReasons.FirstStart)]
        [InlineData("none", RunReasons.FirstStart)]
        [InlineData("2025-02-01", RunReasons.Reexport)]
        [InlineData("none", RunReasons.Reexport)]
        public async Task AnAbandonedFirstStartOrReexport_OfATableSwitchedOff_UnderADateOrNone_IsWarnedOf_WithTheAdviceToSwitchItOnFirst(string scope, string reason)
        {
            var world = await SeedAsync("Local", "confirmed");
            var from = scope == "none" ? ExportStart.None : new ExportStart(ExportStartKind.Date, DateOnly.Parse(scope, System.Globalization.CultureInfo.InvariantCulture));
            world.FirstStart = world.FirstStart with { From = from, EnabledTables = ["Devices2", "DeviceStatusInfo2"] };
            world.State.SetPublishedTable("LogRecords2", enabled: true);
            var keyMin = new DateTime(2025, 1, 10, 0, 0, 0, DateTimeKind.Utc);
            world.State.AddExportRun(new ExportRunRow("LogRecords2", 5, RunKind.Export, reason, reason == RunReasons.Reexport ? "request-7" : null, Published().Generation, 811, reason == RunReasons.Reexport ? new DateTime(2024, 6, 1, 0, 0, 0, DateTimeKind.Utc) : null, null, null, null, null, keyMin, null, 1, 0, RunState.Running, Stamp, null));
            using var capture = new LogLineCapture(typeof(GenerationStarter));

            var result = await Start(world).Step.RunAsync(Token);

            Assert.Equal(GenerationDecisionKind.StartGeneration, result.Decision.Kind);
            var generation = result.Marker.Content.Generation;
            Assert.Equal(RunState.Abandoned, world.State.ExportRuns.Single(run => run.TableName == "LogRecords2" && run.RunNumber == 5).State);
            var key = MarkerContent.FormatTime(keyMin);
            var published = reason == RunReasons.Reexport ? "may not have been published by either generation" : "are published by neither generation";
            Assert.Equal(
                $"WARN|Generation {generation} abandons unfinished run 5 of LogRecords2 ({reason}), which hadn't read its keys from {key}; under InitialExport:From {from} the new generation exports nothing of LogRecords2, which is switched off, so LogRecords2's rows keyed from {key} on {published}; switch LogRecords2 on, then request a re-export of LogRecords2 from {key} to publish them.",
                Assert.Single(capture.Lines, line => line.StartsWith($"WARN|Generation {generation} abandons unfinished run 5 of LogRecords2", StringComparison.Ordinal)));
        }

        // The same, under InitialExport:From All: switching LogRecords2 on later exports all of it, its unread rows
        // included, so nothing is warned of.
        [Theory]
        [InlineData(RunReasons.FirstStart)]
        [InlineData(RunReasons.Reexport)]
        public async Task AnAbandonedFirstStartOrReexport_OfATableSwitchedOff_UnderAll_IsNotWarnedOf(string reason)
        {
            var world = await SeedAsync("Local", "confirmed");
            world.FirstStart = world.FirstStart with { From = ExportStart.All, EnabledTables = ["Devices2", "DeviceStatusInfo2"] };
            world.State.SetPublishedTable("LogRecords2", enabled: true);
            var keyMin = new DateTime(2025, 1, 10, 0, 0, 0, DateTimeKind.Utc);
            world.State.AddExportRun(new ExportRunRow("LogRecords2", 5, RunKind.Export, reason, reason == RunReasons.Reexport ? "request-7" : null, Published().Generation, 811, reason == RunReasons.Reexport ? new DateTime(2024, 6, 1, 0, 0, 0, DateTimeKind.Utc) : null, null, null, null, null, keyMin, null, 1, 0, RunState.Running, Stamp, null));
            using var capture = new LogLineCapture(typeof(GenerationStarter));

            var result = await Start(world).Step.RunAsync(Token);

            Assert.Equal(GenerationDecisionKind.StartGeneration, result.Decision.Kind);
            var generation = result.Marker.Content.Generation;
            Assert.Equal(RunState.Abandoned, world.State.ExportRuns.Single(run => run.TableName == "LogRecords2" && run.RunNumber == 5).State);
            Assert.DoesNotContain(capture.Lines, line => line.StartsWith($"WARN|Generation {generation} abandons unfinished run 5 of LogRecords2", StringComparison.Ordinal));
        }

        // The earlier generation's purge-summary repair of LogRecords2 hadn't read its keys from 2025-01-10, and the
        // confirmed generation starts with LogRecords2 switched off: the start's record switches its row off and lowers
        // its skipped key to the repair's key, for its export once it's switched back on.
        [Fact]
        public async Task AConfirmedGeneration_WithATableSwitchedOff_LowersItsSkippedKey_ToWhatAnAbandonedRepairHadntRead()
        {
            var world = await SeedAsync("Local", "confirmed");
            world.FirstStart = world.FirstStart with { EnabledTables = ["Devices2", "DeviceStatusInfo2"] };
            world.State.SetPublishedTable("LogRecords2", enabled: true);
            var keyMin = new DateTime(2025, 1, 10, 0, 0, 0, DateTimeKind.Utc);
            world.State.AddExportRun(new ExportRunRow("LogRecords2", 4, RunKind.Repair, RunReasons.PurgeSummary, null, Published().Generation, 811, null, keyMin, keyMin.AddDays(1), Stamp.AddDays(-40), Stamp.AddDays(-39), null, null, 1, 0, RunState.Registered, Stamp, null));

            var result = await Start(world).Step.RunAsync(Token);

            Assert.Equal(GenerationDecisionKind.StartGeneration, result.Decision.Kind);
            Assert.Equal(RunState.Abandoned, world.State.ExportRuns.Single(run => run.TableName == "LogRecords2" && run.RunNumber == 4).State);
            Assert.DoesNotContain(world.State.ExportRuns, run => run.Generation == result.Marker.Content.Generation && run.TableName == "LogRecords2");
            var table = world.State.PublishedTable("LogRecords2");
            Assert.Equal((false, (DateTime?)keyMin), (table.Enabled, table.SkippedKeyMin));
        }

        [Theory]
        [MemberData(nameof(Destinations))]
        public async Task TheSeamsPreconditionUnmet_RefusesBeforeAnyWrite(string kind)
        {
            var world = CreateWorld(kind);
            world.Source.TrackingRows[0] = world.Source.TrackingRows[0] with { RecordLastChangedUtc = Stamp.AddMinutes(1) };
            var publisher = Start(world);
            var refusal = await Assert.ThrowsAsync<StartupRefusedException>(() => publisher.Step.RunAsync(Token));
            Assert.Contains(world.Source.TrackingRows[0].ServiceId, refusal.Message);
            Assert.Empty(publisher.Faults.Points);
            Assert.Null(world.State.Instance.PendingGeneration);
            Assert.Null(await Markers(world).ReadAsync(Token));
        }

        [Theory]
        [MemberData(nameof(Destinations))]
        public async Task AFirstPublish_ThatAnotherPublisherBeatsToTheMarker_Stops_AndTheNextStartAsks(string kind)
        {
            var theirs = (Published() with { InstanceId = Guid.NewGuid() }).ToBytes();
            var world = CreateWorld(kind, destination => new FirstToTheMarker(destination, theirs));
            var stop = await Assert.ThrowsAsync<PublisherStopException>(() => Start(world).Step.RunAsync(Token));
            Assert.Contains("created the marker", stop.Message);
            Assert.NotNull(world.State.Instance.PendingGeneration);
            Assert.Null(world.State.Instance.DestinationId);

            var decision = await DecideAsync(world);
            Assert.Equal(GenerationDecisionKind.StopAndAsk, decision.Kind);
            Assert.Contains(GenerationFindings.InstanceDiffers, decision.Findings.Select(finding => finding.Kind));
        }

        [Theory]
        [MemberData(nameof(Destinations))]
        public async Task APendingCyclesNameHoldingOtherContent_StopsAndAsks_AndOnceConfirmed_ANewGenerationLeavesTheFileAlone(string kind)
        {
            var world = CreateWorld(kind);
            var marker = await PublishedMarkerAsync(world, Published());
            world.State.Instance = Gcap(marker);
            await SetMarkersCursorsAsync(world);
            const string path = "LogRecords2/2026-10-22/LogRecords2_part.parquet";
            var theirs = await PublishAsync(world, path, "another database's rows");
            var ours = FileChecksums.Measure(LocalFile("this database's rows"), Token);
            await world.State.RecordCycleAsync(
                new PendingCycleRow(41, Guid.NewGuid(), marker.Content.LogNumber + 1, marker.Content.Generation, marker.Content.GenerationToken, marker.StoreVersion, CycleEffects.None.ToJson(), "[]"),
                [new PendingFileRow(0, 41, PendingFileRole.Data, path, "LogRecords2", OutputKind.Stream, "LogRecordProcessor2", 812, 830, null, null, null, null, null, "{}", 10, ours.SizeBytes, ours.Sha256, ours.Md5, PendingFileState.Recorded)],
                Token);

            var decision = await DecideAsync(world);
            Assert.Equal(GenerationDecisionKind.StopAndAsk, decision.Kind);
            Assert.Equal([GenerationFindings.NameHoldsOtherContent], decision.Findings.Select(finding => finding.Kind));
            await Assert.ThrowsAsync<StartupRefusedException>(() => Start(world).Step.RunAsync(Token));

            world.Setting = decision.ConfirmationCode;
            var publisher = Start(world);
            var result = await publisher.Step.RunAsync(Token);
            Assert.Equal(GenerationDecisionKind.StartGeneration, result.Decision.Kind);
            Assert.Equal(GenerationChecks.ConfirmedReason, result.Marker.Content.GenerationReason);
            Assert.Empty(publisher.Finisher.Calls);
            Assert.Empty((await world.State.ReadPendingAsync(Token)).Cycles);
            Assert.True((await world.Destination.GetFileAsync(path, Token)).Holds(theirs));
        }

        [Theory]
        [MemberData(nameof(Destinations))]
        public async Task APendingCycle_IsFinishedFromTheStepTheMarkerShows_BeforePublishingOn(string kind)
        {
            var world = CreateWorld(kind);
            var marker = await PublishedMarkerAsync(world, Published());
            world.State.Instance = Gcap(marker);
            await SetMarkersCursorsAsync(world);
            var moved = new ManifestFingerprint(830, Stamp, Stamp.AddMinutes(1), 500);
            await world.State.RecordCycleAsync(
                new PendingCycleRow(41, Guid.NewGuid(), marker.Content.LogNumber + 1, marker.Content.Generation, marker.Content.GenerationToken, marker.StoreVersion, new CycleEffects([new StreamEffect("LogRecords2", "LogRecordProcessor2", moved)], []).ToJson(), "[]"),
                [],
                Token);

            var publisher = Start(world);
            var result = await publisher.Step.RunAsync(Token);
            Assert.Equal(GenerationDecisionKind.CarryOn, result.Decision.Kind);
            Assert.Equal([(41L, PendingCycleDisposition.FinishFromAnnouncement, false)], publisher.Finisher.Calls);
            Assert.Equal(marker.Content.LogNumber + 1, result.Marker.Content.LogNumber);
            Assert.Equal(830, world.State.Progress[("LogRecords2", "LogRecordProcessor2")]);
            Assert.Equal(marker.Content.LogNumber + 1, world.State.Instance.LastAppliedLogNumber);
        }

        [Theory]
        [MemberData(nameof(Destinations))]
        public async Task AStreamTheMarkerShowsFurtherOn_TakesItsPosition_OnceEvenAfterACrash(string kind)
        {
            var world = CreateWorld(kind);
            var marker = await PublishedMarkerAsync(world, Published());
            world.State.Instance = Gcap(marker);
            await SetCursorsAsync(world, ("LogRecords2", 700), ("StatusData2", 812));
            // The manifest still holds the entry the marker names: 811 of LogRecords2.
            var lastConsumed = marker.Content.Streams["LogRecords2"].LastConsumed;
            world.State.SetIssuedIdentity(lastConsumed.Id - 1);
            world.State.AddManifestEntry(new ManifestEntry(0, "LogRecords2", "LogRecordProcessor2", GcapManifestEntry.BatchEntryKind, null, lastConsumed.RecordCount, lastConsumed.StampMin, lastConsumed.StampMax, null, null, null, null, GcapLocatorKind.None, null, Stamp));
            world.State.SetIssuedIdentity(900);

            var crashing = Start(world);
            crashing.Faults.CrashAt = FaultPoint.CursorsAdopted;
            await Assert.ThrowsAsync<SimulatedCrashException>(() => crashing.Step.RunAsync(Token));
            Assert.Equal(lastConsumed.Id, world.State.Progress[("LogRecords2", "LogRecordProcessor2")]);

            var again = Start(world);
            var result = await again.Step.RunAsync(Token);
            Assert.Equal(GenerationDecisionKind.CarryOn, result.Decision.Kind);
            Assert.Empty(result.Decision.AdoptedCursors);
            Assert.Empty(again.Faults.Points);
        }

        [Theory]
        [MemberData(nameof(Destinations))]
        public async Task AnIntentTheMarkerNeverReceived_IsCleared_OnceEvenAfterACrash(string kind)
        {
            var world = CreateWorld(kind);
            var marker = await PublishedMarkerAsync(world, Published());
            world.State.Instance = Gcap(marker) with { PendingGeneration = 20261022120000, PendingGenerationToken = "aaaabbbbcccc", PendingGenerationReason = "confirmed" };
            await SetMarkersCursorsAsync(world);

            var crashing = Start(world);
            crashing.Faults.CrashAt = FaultPoint.PendingGenerationCleared;
            await Assert.ThrowsAsync<SimulatedCrashException>(() => crashing.Step.RunAsync(Token));
            Assert.Null(world.State.Instance.PendingGeneration);

            var again = Start(world);
            var result = await again.Step.RunAsync(Token);
            Assert.Equal(GenerationDecisionKind.CarryOn, result.Decision.Kind);
            Assert.False(result.Decision.ClearPendingGenerationIntent);
            Assert.Empty(again.Faults.Points);
            Assert.Equal(world.MarkerVersionBefore, (await Markers(world).ReadAsync(Token)).Content.Version);
        }

        [Theory]
        [MemberData(nameof(Destinations))]
        public async Task APendingCycleOfAnotherGeneration_IsDiscarded_OnceEvenAfterACrash(string kind)
        {
            var world = CreateWorld(kind);
            var marker = await PublishedMarkerAsync(world, Published());
            world.State.Instance = Gcap(marker);
            await SetMarkersCursorsAsync(world);
            await world.State.RecordCycleAsync(new PendingCycleRow(41, Guid.NewGuid(), marker.Content.LogNumber + 1, marker.Content.Generation - 1, marker.Content.GenerationToken, "\"before\"", CycleEffects.None.ToJson(), "[]"), [], Token);

            var crashing = Start(world);
            crashing.Faults.CrashAt = FaultPoint.PendingCycleDiscarded;
            await Assert.ThrowsAsync<SimulatedCrashException>(() => crashing.Step.RunAsync(Token));
            Assert.Empty((await world.State.ReadPendingAsync(Token)).Cycles);

            var again = Start(world);
            Assert.Equal(GenerationDecisionKind.CarryOn, (await again.Step.RunAsync(Token)).Decision.Kind);
            Assert.Empty(again.Faults.Points);
            Assert.Empty(again.Finisher.Calls);
        }

        [Fact]
        public void TheGenerationNumber_IsTheClocksTime_NeverBelowTheMarkersPlusOne()
        {
            var now = new DateTime(2026, 10, 22, 14, 5, 9, DateTimeKind.Utc);
            Assert.Equal(20261022140509, GenerationStarter.NextGenerationNumber(now, null));
            Assert.Equal(20261022140509, GenerationStarter.NextGenerationNumber(now, Published() with { Generation = 20261022140508 }));
            Assert.Equal(20261022140510, GenerationStarter.NextGenerationNumber(now, Published() with { Generation = 20261022140509 }));
            Assert.Equal(20261023000001, GenerationStarter.NextGenerationNumber(now, Published() with { Generation = 20261023000000 }));
        }

        [Fact]
        public void TheReservation_EmptiesThePositions_AndKeepsTheNumbers()
        {
            var current = Published();
            var now = new DateTime(2026, 10, 22, 14, 5, 9, DateTimeKind.Utc);
            var instance = Guid.NewGuid();
            var reserved = GenerationStarter.Reservation(current, instance, "new_fleet", 20261022140509, "0123456789ab", "confirmed", now);
            reserved.Validate();
            Assert.Equal((instance, "new_fleet", 20261022140509L, "0123456789ab", "confirmed", now), (reserved.InstanceId, reserved.Source, reserved.Generation, reserved.GenerationToken, reserved.GenerationReason, reserved.GenerationStartedUtc));
            Assert.Equal((current.DestinationId, current.LogNumber, current.CycleNumber), (reserved.DestinationId, reserved.LogNumber, reserved.CycleNumber));
            Assert.Null(reserved.CycleId);
            Assert.True(reserved.OwesGenerationStarted);
            Assert.Empty(reserved.Streams);
            Assert.Null(reserved.MaxPosition);
            Assert.Equal(current.Runs.ToDictionary(entry => entry.Key, entry => entry.Value.LastRunNumber), reserved.Runs.ToDictionary(entry => entry.Key, entry => entry.Value.LastRunNumber));
            Assert.All(reserved.Runs.Values, runs => Assert.True(runs.MaxTag == null && runs.MaxTagFingerprint == null));

            var created = GenerationStarter.NewMarker(instance, "new_fleet", 20261022140509, "0123456789ab", "first publish", now);
            created.Validate();
            Assert.NotEqual(Guid.Empty, created.DestinationId);
            Assert.NotEqual(created.DestinationId, GenerationStarter.NewMarker(instance, "new_fleet", 20261022140509, "0123456789ab", "first publish", now).DestinationId);
            Assert.Equal((0L, 0L), (created.LogNumber, created.CycleNumber));
            Assert.True(created.OwesGenerationStarted);
            Assert.Empty(created.Runs);
        }

        string LocalFile(string text)
        {
            Directory.CreateDirectory(root);
            var path = Path.Combine(root, $"{Guid.NewGuid():N}.bin");
            File.WriteAllBytes(path, Encoding.UTF8.GetBytes(text));
            return path;
        }

        async Task<FileChecksums> PublishAsync(World world, string path, string text)
        {
            var local = LocalFile(text);
            var checksums = FileChecksums.Measure(local, Token);
            Assert.True((await world.Destination.CreateFileIfAbsentAsync(path, local, checksums, Token)).HoldsFile(checksums));
            return checksums;
        }

        /// <summary>
        /// A destination where another publisher creates its marker just before this one's create.
        /// </summary>
        sealed class FirstToTheMarker(IDestination inner, byte[] theirs) : IDestination
        {
            public string Description => inner.Description;

            public Task ProbeAsync(CancellationToken cancellationToken) => inner.ProbeAsync(cancellationToken);

            public Task<MarkerState> ReadMarkerAsync(CancellationToken cancellationToken) => inner.ReadMarkerAsync(cancellationToken);

            public async Task<string> CreateMarkerAsync(ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
            {
                await inner.CreateMarkerAsync(theirs, cancellationToken);
                return await inner.CreateMarkerAsync(content, cancellationToken);
            }

            public Task<string> ReplaceMarkerAsync(ReadOnlyMemory<byte> content, string expectedVersion, CancellationToken cancellationToken) => inner.ReplaceMarkerAsync(content, expectedVersion, cancellationToken);

            public Task<DestinationFileState> GetFileAsync(string path, CancellationToken cancellationToken) => inner.GetFileAsync(path, cancellationToken);

            public Task<DestinationFileState> AnnounceFileAsync(string path, FileChecksums checksums, CancellationToken cancellationToken) => inner.AnnounceFileAsync(path, checksums, cancellationToken);

            public Task<CreateFileResult> CreateFileIfAbsentAsync(string path, string localFile, FileChecksums checksums, CancellationToken cancellationToken) => inner.CreateFileIfAbsentAsync(path, localFile, checksums, cancellationToken);

            public Task<int> DeleteLeftoverTemporaryFilesAsync(CancellationToken cancellationToken) => inner.DeleteLeftoverTemporaryFilesAsync(cancellationToken);
        }
    }
}
