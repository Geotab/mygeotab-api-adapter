using Dapper;
using Geotab.Checkmate.ObjectModel;
using Geotab.Checkmate.ObjectModel.Charging;
using Geotab.Checkmate.ObjectModel.Engine;
using Geotab.Checkmate.ObjectModel.Fuel;
using Microsoft.Data.SqlClient;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.Services;
using Npgsql;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Tests.ConvergenceDatabaseTests;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The random-kill loop: the published publisher, run as a child process from a copy of its package against a
    /// scratch adapter database and a Local destination, killed at random moments and started again, while the adapter's
    /// own services, in the test, keep writing. Each run's kill lands somewhere from its start-up to several cycles in. A
    /// start refused because the killed process's lease is still fresh is expected, for up to 120 seconds after its last
    /// heartbeat: it must be the lease's refusal and nothing else, and the loop starts again every 15 seconds until one
    /// takes the lease; the lease row is never edited. After each kill the destination is checked
    /// (<see cref="KillLoopLakeCheck"/>); at the end the writing stops, a last run publishes everything, and the tables
    /// written converge. It runs only when MYGEOTABAPIADAPTER_TEST_KILL_LOOP is true, for hours, outside the gate: the
    /// runner names the copy's executable, a short root folder for the lake, and, separately from the connection string,
    /// the database it may use, which the test checks against the server's own name before it writes anything. The
    /// publisher refuses a login with more than its own rights, so the child never uses the connection string's login: on
    /// PostgreSQL it takes the publisher's role, and on SQL Server the runner names a separate SQL login, and its password,
    /// whose database user holds the publisher's rights only.
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public sealed class PublisherKillLoopProcessTests : IDisposable
    {
        const string Variable = "MYGEOTABAPIADAPTER_TEST_KILL_LOOP";
        const string EngineVariable = "MYGEOTABAPIADAPTER_TEST_KILL_LOOP_ENGINE";
        const string PublisherVariable = "MYGEOTABAPIADAPTER_TEST_KILL_LOOP_PUBLISHER";
        const string RootVariable = "MYGEOTABAPIADAPTER_TEST_KILL_LOOP_ROOT";
        const string KillsVariable = "MYGEOTABAPIADAPTER_TEST_KILL_LOOP_KILLS";
        const string HarnessDatabaseVariable = "MYGEOTABAPIADAPTER_TEST_HARNESS_DATABASE";
        const string SqlServerLoginVariable = "MYGEOTABAPIADAPTER_TEST_KILL_LOOP_SQLSERVER_LOGIN";
        const string SqlServerPasswordVariable = "MYGEOTABAPIADAPTER_TEST_KILL_LOOP_SQLSERVER_PASSWORD";
        const string LeaseRefusal = "Another Cloud Analytics Publisher holds the lease on this adapter database";
        const int DefaultKills = 200;

        static readonly TimeSpan KillWindow = TimeSpan.FromSeconds(20);
        static readonly TimeSpan RefusalRetry = TimeSpan.FromSeconds(15);
        static readonly TimeSpan RunningAfter = TimeSpan.FromSeconds(10);
        static readonly TimeSpan DrainLimit = TimeSpan.FromMinutes(10);

        readonly string scratch = Path.Combine(Path.GetTempPath(), "gcap-kill-loop-tests", Guid.NewGuid().ToString("N")[..8]);

        public void Dispose()
        {
            try
            {
                Directory.Delete(scratch, recursive: true);
            }
            catch (IOException)
            {
            }
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task KilledAtRandomMoments_ThePublisherLeavesNoPartialOrSecondFile_AndTheTablesConverge(string provider)
        {
            Assert.SkipUnless(string.Equals(Environment.GetEnvironmentVariable(Variable), "true", StringComparison.OrdinalIgnoreCase),
                $"Set {Variable} to true, with {PublisherVariable}, {RootVariable} and {HarnessDatabaseVariable}, to run the kill loop.");
            var engine = Environment.GetEnvironmentVariable(EngineVariable);
            Assert.SkipWhen(string.IsNullOrEmpty(engine) == false && string.Equals(engine, provider, StringComparison.OrdinalIgnoreCase) == false, $"{EngineVariable} picks {engine}.");
            Assert.SkipWhen(provider == "SQLServer" && (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(SqlServerLoginVariable)) || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(SqlServerPasswordVariable))),
                $"Set {SqlServerLoginVariable} and {SqlServerPasswordVariable} to run the kill loop on SQL Server: the publisher's own SQL login, whose database user holds the publisher's rights only.");
            var token = TestContext.Current.CancellationToken;
            var executable = Required(PublisherVariable);
            Assert.True(File.Exists(executable), $"{PublisherVariable} names {executable}, which isn't there.");
            AssertTheCopysDestinationIsLocal(Path.Combine(Path.GetDirectoryName(executable), "appsettings.json"));
            await AssertTheHarnessDatabaseAsync(provider);
            var kills = int.TryParse(Environment.GetEnvironmentVariable(KillsVariable), NumberStyles.None, CultureInfo.InvariantCulture, out var asked) ? asked : DefaultKills;

            var root = Required(RootVariable);
            var lake = Path.Combine(root, "lake");
            var work = Path.Combine(root, "work");
            var logs = Path.Combine(root, "logs");
            Assert.False(Directory.Exists(lake) && Directory.EnumerateFileSystemEntries(lake).Any(), $"{lake} holds an earlier run's files: empty it first.");
            Directory.CreateDirectory(lake);
            Directory.CreateDirectory(work);
            Directory.CreateDirectory(logs);
            using var progress = new StreamWriter(Path.Combine(logs, "loop.log"), append: true) { AutoFlush = true };
            void Note(string line) => progress.WriteLine($"{DateTime.UtcNow:O} {provider} {line}");
            var seed = Environment.TickCount;
            Note($"started: {kills} kills, seed {seed}, publisher {executable}");

            await using var world = await ConvergenceWorld.CreateAsync(provider, scratch);
            await world.WriteSourceRowAsync("gcap_kill_loop");
            world.Adapter.Cacher<User>().Stage([UserOf(1, isDriver: true)]);
            await world.StepAsync<UserProcessor2>();
            await using var checks = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            var environment = ChildEnvironment(provider, lake, work);
            var references = Path.Combine(scratch, "reference");

            using var stopWriting = CancellationTokenSource.CreateLinkedTokenSource(token);
            var written = new Written();
            var writer = Task.Run(() => WriteAsync(world, written, new Random(seed + 1), stopWriting.Token), token);
            PublisherChild child = null;
            try
            {
                var random = new Random(seed);
                // Whose lease a start may meet: each process killed here, and the one an earlier run left, if any.
                var killed = new HashSet<int>();
                if (await LeaseHolderAsync(checks, provider) is int earlier)
                {
                    killed.Add(earlier);
                }
                for (int kill = 0, start = 0; kill < kills; start++)
                {
                    if (writer.IsFaulted)
                    {
                        await writer;
                    }
                    child = PublisherChild.Start(executable, environment, Path.Combine(logs, $"start-{start:D5}.log"));
                    var delay = TimeSpan.FromMilliseconds(random.Next(0, (int)KillWindow.TotalMilliseconds));
                    var endedByItself = await child.WaitForExitAsync(delay, token);
                    if (endedByItself == false)
                    {
                        await child.KillAsync(token);
                    }
                    // A refusal is logged a moment before its exit, so a kill can land between the two.
                    if (endedByItself || child.Output.Contains(LeaseRefusal, StringComparison.Ordinal))
                    {
                        AssertRefusedForTheLease(child, killed, start, endedByItself);
                        Note($"start {start}: refused for the lease{(endedByItself ? "" : ", killed as it ended")}");
                        child.Dispose();
                        child = null;
                        await Task.Delay(RefusalRetry, token);
                        continue;
                    }
                    AssertNoErrors(child, start);
                    killed.Add(child.Id);
                    kill++;
                    var sound = await KillLoopLakeCheck.AssertSoundAsync(checks, provider, lake, world.Publisher.SourceName, references);
                    Note($"kill {kill}: start {start}, process {child.Id}, after {delay.TotalSeconds:F1} s; {sound} data files sound; {written.Ticks} batches written");
                    child.Dispose();
                    child = null;
                }

                await stopWriting.CancelAsync();
                try
                {
                    await writer;
                }
                catch (OperationCanceledException)
                {
                }
                child = await StartTakingTheLeaseAsync(executable, environment, logs, killed, Note, token);
                await DrainAsync(world, child, token);
                await child.KillAsync(token);
                var final = await KillLoopLakeCheck.AssertSoundAsync(checks, provider, lake, world.Publisher.SourceName, references);
                Note($"drained: {final} data files sound; {written.Ticks} batches written");
            }
            finally
            {
                child?.Dispose();
                await stopWriting.CancelAsync();
                await Task.WhenAny(writer);
            }

            var devices = TestDevices;
            Assert.Equal(written.Ticks, await ConvergenceCheck.AssertConvergedAsync(world.Admin, provider, lake, TableDeclarations.LogRecords2, devices));
            Assert.Equal(written.Ticks, await ConvergenceCheck.AssertConvergedAsync(world.Admin, provider, lake, TableDeclarations.StatusData2, devices));
            Assert.Equal(1, await ConvergenceCheck.AssertConvergedAsync(world.Admin, provider, lake, TableDeclarations.ChargeEvents2, devices));
            Assert.Equal(1, await ConvergenceCheck.AssertConvergedAsync(world.Admin, provider, lake, TableDeclarations.DriverChanges2, devices));
            Assert.Equal(1, await ConvergenceCheck.AssertConvergedAsync(world.Admin, provider, lake, TableDeclarations.FuelAndEnergyUsed2, devices));
            Note("converged");
        }

        static string Required(string variable)
        {
            var value = Environment.GetEnvironmentVariable(variable);
            Assert.False(string.IsNullOrWhiteSpace(value), $"Set {variable} to run the kill loop.");
            return value;
        }

        // The copy's own settings choose the Local destination and hold no cloud store's values, only the shipped
        // placeholders: the test process's network guard doesn't cover a child.
        static void AssertTheCopysDestinationIsLocal(string settingsPath)
        {
            Assert.True(File.Exists(settingsPath), $"The copy has no {settingsPath}.");
            using var settings = JsonDocument.Parse(File.ReadAllText(settingsPath), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var destination = settings.RootElement.GetProperty("PublisherSettings").GetProperty("Destination");
            Assert.Equal("Local", destination.GetProperty("Type").GetString());
            foreach (var store in new[] { "S3", "AdlsGen2" })
            {
                if (destination.TryGetProperty(store, out var section) == false)
                {
                    continue;
                }
                foreach (var setting in section.EnumerateObject())
                {
                    var value = setting.Value.ValueKind == JsonValueKind.String ? setting.Value.GetString() : setting.Value.GetRawText();
                    Assert.True(value.Length == 0 || (value.StartsWith('<') && value.EndsWith('>')) || value == "ManagedIdentity",
                        $"The copy's {store}:{setting.Name} holds a value, not the shipped placeholder.");
                }
            }
        }

        // The database the connection string reaches, by the server's own name: never the adapter's default, and only the
        // one the runner names apart from the connection string. Before anything is written.
        static async Task AssertTheHarnessDatabaseAsync(string provider)
        {
            var allowed = Required(HarnessDatabaseVariable);
            await using var connection = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            var name = await connection.ExecuteScalarAsync<string>(provider == "SQLServer" ? "SELECT DB_NAME();" : "SELECT current_database();");
            Assert.False(string.Equals(name, "geotabadapterdb", StringComparison.OrdinalIgnoreCase), "The kill loop never runs against geotabadapterdb.");
            Assert.True(string.Equals(name, allowed, StringComparison.OrdinalIgnoreCase), $"The connection string reaches {name}, not {allowed}, which {HarnessDatabaseVariable} names.");
        }

        // The child's whole environment: the system's own variables a process needs, and the publisher's settings. It runs
        // with the publisher's rights only: on PostgreSQL as the publisher's role, on SQL Server as the login the runner
        // names.
        static Dictionary<string, string> ChildEnvironment(string provider, string lake, string work)
        {
            var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in new[] { "SystemRoot", "SystemDrive", "windir", "ComSpec", "PATH", "PATHEXT", "TEMP", "TMP", "USERPROFILE", "LOCALAPPDATA", "APPDATA", "ProgramData", "COMPUTERNAME", "USERNAME", "PROCESSOR_ARCHITECTURE", "NUMBER_OF_PROCESSORS" })
            {
                if (Environment.GetEnvironmentVariable(name) is string value)
                {
                    environment[name] = value;
                }
            }
            var connection = GcapDatabaseTestSupport.ConnectionStringOrSkip(provider);
            if (provider == "PostgreSQL")
            {
                connection = new NpgsqlConnectionStringBuilder(connection) { Options = "-c role=geotabpublisher_client" }.ConnectionString;
            }
            else
            {
                connection = new SqlConnectionStringBuilder(connection) { IntegratedSecurity = false, UserID = Required(SqlServerLoginVariable), Password = Required(SqlServerPasswordVariable) }.ConnectionString;
            }
            environment["DatabaseSettings__DatabaseProviderType"] = provider;
            environment["DatabaseSettings__DatabaseConnectionString"] = connection;
            environment["PublisherSettings__Destination__Type"] = "Local";
            environment["PublisherSettings__Destination__Local__RootPath"] = lake;
            environment["PublisherSettings__WorkingDirectory"] = work;
            // Several cycles in each kill's window, and every snapshot due each minute.
            environment["PublisherSettings__Files__MaxFileDelaySeconds"] = "2";
            foreach (var table in TableDeclarations.All.Where(table => table.TableClass == PublishedTableClass.FullExport))
            {
                environment[$"PublisherSettings__Snapshots__IntervalMinutes__{table.TableName}"] = "1";
            }
            return environment;
        }

        // A run that ended by itself before its kill: refused because a killed process's lease is still fresh, and for
        // nothing else. The holder is the last killed process that took the lease, which one killed early in its start
        // hadn't; the first start of all may meet an earlier run's.
        static void AssertRefusedForTheLease(PublisherChild child, IReadOnlySet<int> killed, int start, bool endedByItself = true)
        {
            var output = child.Output;
            Assert.True((endedByItself == false || child.ExitCode == 1) && output.Contains(LeaseRefusal, StringComparison.Ordinal),
                $"Start {start} ended by itself with exit code {child.ExitCode}, not refused for the lease:{Environment.NewLine}{Tail(output)}");
            var holder = System.Text.RegularExpressions.Regex.Match(output, System.Text.RegularExpressions.Regex.Escape(LeaseRefusal) + ": process ([0-9]+) on this machine");
            Assert.True(holder.Success && killed.Contains(int.Parse(holder.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture)),
                $"Start {start}'s refusal doesn't name a process killed here or left by an earlier run ({string.Join(", ", killed)}):{Environment.NewLine}{Tail(output)}");
            var others = child.ErrorLines.Where(line => line.Contains(LeaseRefusal, StringComparison.Ordinal) == false).ToList();
            Assert.True(others.Count == 0, $"Start {start}, refused for the lease, logged other errors:{Environment.NewLine}{string.Join(Environment.NewLine, others)}");
        }

        // The process holding the lease on this machine before the loop starts, if any: an earlier run's last. Read only.
        static Task<int?> LeaseHolderAsync(DbConnection checks, string provider) => checks.ExecuteScalarAsync<int?>(provider == "SQLServer"
            ? "SELECT [ProcessId] FROM [gcap].[PublisherLease] WHERE [id] = 1 AND [MachineName] = @Machine;"
            : "SELECT \"ProcessId\" FROM gcap.\"PublisherLease\" WHERE \"id\" = 1 AND \"MachineName\" = @Machine;", new { Machine = Environment.MachineName });

        // A running publisher logs no error up to its kill.
        static void AssertNoErrors(PublisherChild child, int start)
        {
            var errors = child.ErrorLines;
            Assert.True(errors.Count == 0, $"Start {start} logged errors:{Environment.NewLine}{string.Join(Environment.NewLine, errors)}");
        }

        // Starts the publisher until a run takes the lease: one still running after a few seconds, the refusals before it
        // the lease's.
        static async Task<PublisherChild> StartTakingTheLeaseAsync(string executable, IReadOnlyDictionary<string, string> environment, string logs, IReadOnlySet<int> killed, Action<string> note, CancellationToken token)
        {
            for (var attempt = 0; ; attempt++)
            {
                Assert.True(attempt < 20, "No start took the lease in 20 attempts.");
                var child = PublisherChild.Start(executable, environment, Path.Combine(logs, $"drain-{attempt:D2}.log"));
                if (await child.WaitForExitAsync(RunningAfter, token) == false)
                {
                    note($"drain start {attempt}: running, process {child.Id}");
                    return child;
                }
                AssertRefusedForTheLease(child, killed, -1 - attempt);
                child.Dispose();
                await Task.Delay(RefusalRetry, token);
            }
        }

        // The last run, the writing stopped, until nothing waits: every batch consumed, every run finished, no pending
        // cycle. The world's own reads, on its connection, which the writer no longer uses.
        static async Task DrainAsync(ConvergenceWorld world, PublisherChild child, CancellationToken token)
        {
            var until = DateTime.UtcNow + DrainLimit;
            while (true)
            {
                Assert.False(child.HasExited, $"The last run ended by itself, exit code {(child.HasExited ? child.ExitCode : 0)}:{Environment.NewLine}{Tail(child.Output)}");
                AssertNoErrors(child, -1);
                try
                {
                    await world.AssertNothingPendingAsync();
                    return;
                }
                catch (Xunit.Sdk.XunitException) when (DateTime.UtcNow < until)
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), token);
                }
            }
        }

        static string Tail(string output) => output.Length <= 4_000 ? output : output[^4_000..];

        // What the writer wrote, read by the loop for its notes and at the end.
        sealed class Written
        {
            int ticks;

            public int Ticks
            {
                get => Volatile.Read(ref ticks);
                set => Volatile.Write(ref ticks, value);
            }
        }

        // Every 3 to 10 seconds, through the adapter's own processors: a log record and a status data, on the devices in
        // turn, a minute later each round (class A), and the one charge event, driver change and fuel and energy record
        // again at the next version (class U, updated in place). The location services stay unstepped: a restart starts
        // their settling hold again, so under the kills they would never settle.
        static async Task WriteAsync(ConvergenceWorld world, Written written, Random random, CancellationToken token)
        {
            for (var tick = 0; ; tick++)
            {
                var device = tick % AdapterTablesDatabaseSupport.DeviceCount + 1;
                var minute = tick / AdapterTablesDatabaseSupport.DeviceCount;
                // A log record's id holds its device and minute: past 999 minutes it would take the next device's.
                Assert.True(minute < 1000, "The writer ran out of log record ids.");
                await world.FeedAsync<LogRecordProcessor2, LogRecord>(LogRecords(device, minute, 1));
                await world.FeedAsync<StatusDataProcessor2, StatusData>([StatusDataAt(tick, device, minute)]);
                await world.FeedAsync<ChargeEventProcessor2, ChargeEvent>([ChargeEventOf(tick + 1)]);
                await world.FeedAsync<DriverChangeProcessor2, DriverChange>([DriverChangeOf(DriverChangeType.Driver, tick + 1)]);
                await world.FeedAsync<FuelAndEnergyUsedProcessor2, FuelAndEnergyUsed>([FuelAndEnergyUsedOf(tick + 1)]);
                written.Ticks = tick + 1;
                await Task.Delay(TimeSpan.FromMilliseconds(random.Next(3_000, 10_000)), token);
            }
        }
    }
}
