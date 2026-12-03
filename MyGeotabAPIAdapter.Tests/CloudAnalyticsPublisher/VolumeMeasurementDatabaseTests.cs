using Dapper;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The volume measurements: a database filled from the <see cref="VolumeModel"/> by <see cref="VolumeGenerator"/>,
    /// then the publisher's reads measured on it through its own code (<see cref="VolumeMeasurer"/>): steady-state stream
    /// reads in each episode of the last day, a six-hour backlog, the location backlog, export pages, and each statement
    /// shape's generic plan; and the adapter's own writes beside them. Opt-in and for hours:
    /// MYGEOTABAPIADAPTER_TEST_MEASURE names the step (VolumeFill, then Volume or VolumeAdapter),
    /// MYGEOTABAPIADAPTER_TEST_MEASURE_ENGINE may pick one engine, MYGEOTABAPIADAPTER_TEST_RESULTS_DIRECTORY takes the
    /// results, and the database the connection string reaches must be the one MYGEOTABAPIADAPTER_TEST_HARNESS_DATABASE
    /// names apart from it, which the test checks before anything else.
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public sealed partial class VolumeMeasurementDatabaseTests
    {
        const string MeasureVariable = "MYGEOTABAPIADAPTER_TEST_MEASURE";
        const string EngineVariable = "MYGEOTABAPIADAPTER_TEST_MEASURE_ENGINE";
        const string ResultsVariable = "MYGEOTABAPIADAPTER_TEST_RESULTS_DIRECTORY";
        const string HarnessDatabaseVariable = "MYGEOTABAPIADAPTER_TEST_HARNESS_DATABASE";
        const string DevicesVariable = "MYGEOTABAPIADAPTER_TEST_MEASURE_DEVICES";
        const string DaysVariable = "MYGEOTABAPIADAPTER_TEST_MEASURE_DAYS";

        /// <summary>The model's seed, so every fill is the same.</summary>
        const int Seed = 1007;

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task Fill_TheVolumeDatabase_FromTheModel(string provider)
        {
            var results = await RequireStepAsync("VolumeFill", provider);
            var token = TestContext.Current.CancellationToken;
            await using var admin = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            using var log = new StreamWriter(Path.Combine(results, $"volume-fill-{provider}.log"), append: true) { AutoFlush = true };
            void Note(string line)
            {
                log.WriteLine($"{DateTime.UtcNow:O} {line}");
                TestContext.Current.TestOutputHelper?.WriteLine(line);
            }
            // A smaller fleet over fewer days smokes the generator and the harness; the measurements take the defaults.
            var devices = int.TryParse(Environment.GetEnvironmentVariable(DevicesVariable), out var smallFleet) ? smallFleet : VolumeModel.DeviceCount;
            var days = int.TryParse(Environment.GetEnvironmentVariable(DaysVariable), out var fewerDays) ? fewerDays : VolumeModel.DefaultDays;
            var model = new VolumeModel(DateTime.UtcNow, Seed, devices, days);
            Note($"filling: T0 {model.T0:O}, seed {Seed}, {model.Devices} devices over {model.Span.TotalDays} days");
            var summary = await VolumeGenerator.FillAsync(admin, provider, model, Note, token);
            await File.WriteAllTextAsync(Path.Combine(results, $"volume-fill-{provider}.json"), JsonSerializer.Serialize(new { model.T0, Seed, summary }, new JsonSerializerOptions { WriteIndented = true }), token);
            Note("filled");
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task Measure_ThePublishersReads_AtVolume(string provider)
        {
            var results = await RequireStepAsync("Volume", provider);
            var token = TestContext.Current.CancellationToken;
            // Each run's results apart, by its start.
            var tag = DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
            await using var measurer = await VolumeMeasurer.CreateAsync(provider, results, tag);
            using var log = new StreamWriter(Path.Combine(results, $"volume-measure-{provider}.log"), append: true) { AutoFlush = true };
            void Note(string line)
            {
                log.WriteLine($"{DateTime.UtcNow:O} {line}");
                TestContext.Current.TestOutputHelper?.WriteLine(line);
            }
            var t0 = await T0Async(measurer, provider);
            var start = await measurer.Admin.ExecuteScalarAsync<DateTime>($"SELECT MIN({AdapterTablesDatabaseSupport.Quote(provider, "DateTime")}) FROM {AdapterTablesDatabaseSupport.TableName(provider, "LogRecords2")};", commandTimeout: 0);
            Note($"measuring, run {tag}: data from {start:O}, T0 {t0:O}");
            await measurer.WaitForAutovacuumAsync(Note, token);
            // SQL Server keeps a plan per statement text; an earlier run's would decide this one's.
            await measurer.ClearPlanCacheAsync();
            var violations = new List<string>();

            foreach (var (episode, from) in new[] { ("E1", t0.AddHours(-21)), ("E2", t0.AddHours(-15)), ("E3", t0.AddHours(-8)), ("E4", t0.AddHours(-1)) })
            {
                Note($"V1 {episode} from {from:O}; other activity {await measurer.OtherActivityAsync()}");
                foreach (var table in ClassA)
                {
                    await SteadyStateAsync(measurer, episode, table, from, ClassAMinutes, violations, Note, token);
                }
                if (episode is "E1" or "E2")
                {
                    foreach (var table in ClassL)
                    {
                        await SteadyStateAsync(measurer, episode, table, from, ClassLMinutes, violations, Note, token);
                    }
                }
            }

            Note($"V2: the publisher down for E1; other activity {await measurer.OtherActivityAsync()}");
            foreach (var table in ClassA.Concat(ClassL))
            {
                await BacklogAsync(measurer, "V2", "E1", table, t0.AddHours(-24), t0.AddHours(-18), violations, Note, token);
            }

            // On SQL Server, first with the plans V1 and V2 compiled, as a publisher running through the outage would read
            // it; then after a clear, with plans compiled on the backlog's own statements, as one restarted in it would. On
            // PostgreSQL, whose statements keep no plan, the second pass is a repeat.
            Note($"V3: the location backlog; other activity {await measurer.OtherActivityAsync()}");
            await BacklogAsync(measurer, "V3", "E4", TableDeclarations.StatusDataLocations2, t0 - VolumeGenerator.LocationsRestartedBefore, t0, violations, Note, token);
            await measurer.ClearPlanCacheAsync();
            Note($"V3 again, with SQL Server's plans cleared; other activity {await measurer.OtherActivityAsync()}");
            await BacklogAsync(measurer, "V3", "E4 again", TableDeclarations.StatusDataLocations2, t0 - VolumeGenerator.LocationsRestartedBefore, t0, violations, Note, token);

            Note($"V4: export pages; other activity {await measurer.OtherActivityAsync()}");
            foreach (var table in new[] { TableDeclarations.LogRecords2, TableDeclarations.StatusData2, TableDeclarations.StatusDataLocations2 })
            {
                await ExportPagesAsync(measurer, provider, table, start, t0, Note, token);
            }

            Note($"measured; {violations.Count} invariant violation(s)");
            await File.WriteAllLinesAsync(Path.Combine(results, $"volume-{provider}-violations.txt"), violations, token);
            Assert.True(violations.Count == 0, $"The generated data broke {violations.Count} invariant(s), first: {violations.FirstOrDefault()}");
        }

        // The step's variables, and the database the connection string reaches, checked by the server's own name: never
        // the adapter's default, and only the one the runner names apart from the connection string.
        static async Task<string> RequireStepAsync(string step, string provider)
        {
            var steps = Environment.GetEnvironmentVariable(MeasureVariable) ?? "";
            Assert.SkipUnless(steps.Split(',', StringSplitOptions.TrimEntries).Contains(step, StringComparer.OrdinalIgnoreCase), $"Set {MeasureVariable} to {step}, with {ResultsVariable} and {HarnessDatabaseVariable}, to run this measurement.");
            var engine = Environment.GetEnvironmentVariable(EngineVariable);
            Assert.SkipWhen(string.IsNullOrEmpty(engine) == false && string.Equals(engine, provider, StringComparison.OrdinalIgnoreCase) == false, $"{EngineVariable} picks {engine}.");
            var results = Environment.GetEnvironmentVariable(ResultsVariable);
            Assert.False(string.IsNullOrWhiteSpace(results), $"Set {ResultsVariable} to run this measurement.");
            Directory.CreateDirectory(results);
            var allowed = Environment.GetEnvironmentVariable(HarnessDatabaseVariable);
            Assert.False(string.IsNullOrWhiteSpace(allowed), $"Set {HarnessDatabaseVariable} to run this measurement.");
            await using var connection = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            var name = await connection.ExecuteScalarAsync<string>(provider == "SQLServer" ? "SELECT DB_NAME();" : "SELECT current_database();");
            Assert.False(string.Equals(name, "geotabadapterdb", StringComparison.OrdinalIgnoreCase), "The volume measurements never run against geotabadapterdb.");
            Assert.True(string.Equals(name, allowed, StringComparison.OrdinalIgnoreCase), $"The connection string reaches {name}, not {allowed}, which {HarnessDatabaseVariable} names.");
            return results;
        }

        // The model's T0, from the data: the hour after the newest generated log record's batch, whatever the adapter's
        // side has written since.
        static Task<DateTime> T0Async(VolumeMeasurer measurer, string provider) => T0Async(measurer.Admin, provider);

        static async Task<DateTime> T0Async(System.Data.Common.DbConnection admin, string provider)
        {
            var newest = await admin.ExecuteScalarAsync<DateTime>($"SELECT MAX({AdapterTablesDatabaseSupport.Quote(provider, "RecordCreationTimeUtc")}) FROM {AdapterTablesDatabaseSupport.TableName(provider, "LogRecords2")} WHERE {AdapterTablesDatabaseSupport.Quote(provider, "id")} < @AdapterSide;", new { AdapterSide = AdapterSideFirstLogRecordId }, commandTimeout: 0);
            return new DateTime(newest.Ticks - newest.Ticks % TimeSpan.TicksPerHour, DateTimeKind.Unspecified).AddHours(1);
        }
    }
}
