using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Moq;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.Models;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Each adapter's start-up check, as its own <c>Program.CreateHostBuilder</c> wires it: the host builds without running it, uses the <see cref="StartupCheckHostLifetime"/>, and runs it when it starts, before it creates any hosted service. The configuration is the adapter's shipped file with a PostgreSQL connection string to a port that refuses connections, so nothing is ever reached; the validators are replaced with fakes, and the service trackers with strict mocks, so that a hosted service created before the check fails at once instead of trying the database.
    /// </summary>
    public class ProgramStartupCheckTests
    {
        internal const string RefusedConnectionString = "Server=127.0.0.1;Port=9;Database=never_used;User Id=nobody;Password=x";
        const string AdapterCheck = "adapter";
        const string GcapVersionCheck = "gcap version";
        const string GcapObjectsCheck = "gcap objects";
        static readonly TimeSpan HostTimeout = TimeSpan.FromSeconds(30);

        /// <summary>
        /// The checks that ran, in order.
        /// </summary>
        sealed class CheckLog
        {
            readonly ConcurrentQueue<string> checks = new();
            public void Add(string name) => checks.Enqueue(name);
            public string[] Checks => checks.ToArray();
        }

        /// <summary>
        /// A check that records its call, then throws <see cref="Failure"/> if it has one.
        /// </summary>
        sealed class FakeCheck(CheckLog checkLog, string name, Exception failure = null) : IDatabaseValidator, IDIGAdapterDatabaseValidator, IGcapDatabaseValidator, IGcapStartupChecker
        {
            public Exception Failure => failure;

            public void ValidateDatabaseVersion() => Run();

            public void CheckObjectsAndRights() => Run();

            void Run()
            {
                checkLog.Add(name);
                if (failure != null)
                {
                    throw failure;
                }
            }
        }

        /// <summary>
        /// Whether the sentinel hosted service was created.
        /// </summary>
        sealed class SentinelLog
        {
            int created;
            public void Created() => Interlocked.Increment(ref created);
            public bool WasCreated => Volatile.Read(ref created) > 0;
        }

        /// <summary>
        /// A hosted service that records its creation: the host creates every hosted service together, so its creation shows that the host got that far.
        /// </summary>
        sealed class SentinelService : IHostedService
        {
            public SentinelService(SentinelLog sentinelLog) => sentinelLog.Created();

            public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

            public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        }

        /// <summary>
        /// The folder of the adapter project <paramref name="projectFolderName"/>, found as the other tests find the adapter's shipped configuration file: beside the test project's folder.
        /// </summary>
        internal static string AdapterProjectPath(string projectFolderName)
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory != null && File.Exists(Path.Combine(directory.FullName, "MyGeotabAPIAdapter.Tests.csproj")) == false)
            {
                directory = directory.Parent;
            }
            var testProjectPath = directory?.FullName ?? throw new InvalidOperationException($"No folder containing MyGeotabAPIAdapter.Tests.csproj was found above '{AppContext.BaseDirectory}'.");
            return Path.GetFullPath(Path.Combine(testProjectPath, "..", projectFolderName));
        }

        /// <summary>
        /// Gives <paramref name="hostBuilder"/> the shipped configuration file in <paramref name="projectFolderName"/>, with <paramref name="settings"/> over it, in place of every other configuration source.
        /// </summary>
        internal static IHostBuilder UseShippedConfiguration(IHostBuilder hostBuilder, string projectFolderName, IDictionary<string, string> settings)
        {
            return hostBuilder.ConfigureAppConfiguration((_, builder) =>
            {
                builder.Sources.Clear();
                builder.SetBasePath(AdapterProjectPath(projectFolderName))
                    .AddJsonFile("appsettings.json")
                    .AddInMemoryCollection(settings);
            });
        }

        /// <summary>
        /// Builds the API Adapter's host from its own builder, with <paramref name="settings"/> over the shared ones, the given fakes for its checks, strict service trackers and the sentinel.
        /// </summary>
        static IHost BuildApiAdapterHost(IDictionary<string, string> settings, FakeCheck adapterCheck, FakeCheck gcapVersionCheck, FakeCheck gcapObjectsCheck, SentinelLog sentinelLog)
        {
            var allSettings = new Dictionary<string, string>
            {
                ["DatabaseSettings:DatabaseProviderType"] = "PostgreSQL",
                ["DatabaseSettings:DatabaseConnectionString"] = RefusedConnectionString,
                ["LoginSettings:MyGeotabServer"] = "example.invalid",
                ["LoginSettings:MyGeotabDatabase"] = "example",
                ["LoginSettings:MyGeotabUser"] = "nobody@example.invalid",
                ["LoginSettings:MyGeotabPassword"] = "x",
            };
            foreach (var setting in settings)
            {
                allSettings[setting.Key] = setting.Value;
            }
            return UseShippedConfiguration(global::MyGeotabAPIAdapter.Program.CreateHostBuilder([]), "MyGeotabAPIAdapter", allSettings)
                .ConfigureServices(services =>
                {
                    services.RemoveAll<IDatabaseValidator>();
                    services.AddSingleton<IDatabaseValidator>(adapterCheck);
                    services.RemoveAll<IGcapDatabaseValidator>();
                    services.AddSingleton<IGcapDatabaseValidator>(gcapVersionCheck);
                    services.RemoveAll<IGcapStartupChecker>();
                    services.AddSingleton<IGcapStartupChecker>(gcapObjectsCheck);
                    services.RemoveAll<global::MyGeotabAPIAdapter.IServiceTracker<DbOServiceTracking>>();
                    services.AddSingleton(new Mock<global::MyGeotabAPIAdapter.IServiceTracker<DbOServiceTracking>>(MockBehavior.Strict).Object);
                    services.RemoveAll<global::MyGeotabAPIAdapter.IServiceTracker<DbOServiceTracking2>>();
                    services.AddSingleton(new Mock<global::MyGeotabAPIAdapter.IServiceTracker<DbOServiceTracking2>>(MockBehavior.Strict).Object);
                    services.AddSingleton(sentinelLog);
                    services.AddHostedService<SentinelService>();
                })
                .Build();
        }

        /// <summary>
        /// Builds the DIG Adapter's host from its own builder, with the given fake for its check, a strict service tracker and the sentinel.
        /// </summary>
        static IHost BuildDigAdapterHost(FakeCheck adapterCheck, SentinelLog sentinelLog, IDictionary<string, string> extraSettings = null)
        {
            var settings = new Dictionary<string, string>
            {
                ["DatabaseSettings:DatabaseProviderType"] = "PostgreSQL",
                ["DatabaseSettings:DatabaseConnectionString"] = RefusedConnectionString,
                ["MyAdminSettings:MyAdminAPIEndpoint"] = "https://example.invalid/",
                ["DIGSettings:DIGAPIEndpoint"] = "https://example.invalid/",
            };
            foreach (var setting in extraSettings ?? new Dictionary<string, string>())
            {
                settings[setting.Key] = setting.Value;
            }
            return UseShippedConfiguration(global::GeotabDIGAdapter.Program.CreateHostBuilder([]), "GeotabDIGAdapter", settings)
                .ConfigureServices(services =>
                {
                    services.RemoveAll<IDIGAdapterDatabaseValidator>();
                    services.AddSingleton<IDIGAdapterDatabaseValidator>(adapterCheck);
                    services.RemoveAll<global::GeotabDIGAdapter.IServiceTracker<DbGdaOServiceTracking>>();
                    services.AddSingleton(new Mock<global::GeotabDIGAdapter.IServiceTracker<DbGdaOServiceTracking>>(MockBehavior.Strict).Object);
                    services.AddSingleton(sentinelLog);
                    services.AddHostedService<SentinelService>();
                })
                .Build();
        }

        /// <summary>
        /// Asserts what holds for either adapter: the host was built without running the check and uses the wrapper; starting it runs the check once and fails with the check's exception, before any hosted service is created.
        /// </summary>
        static async Task AssertTheCheckRunsWhenTheHostStartsAsync(IHost host, CheckLog checkLog, FakeCheck adapterCheck, SentinelLog sentinelLog, CancellationToken cancellationToken)
        {
            Assert.Empty(checkLog.Checks);
            host.ThrowIfStartupCheckBypassed();
            Assert.IsType<StartupCheckHostLifetime>(host.Services.GetRequiredService<IHostLifetime>());

            var exception = await Assert.ThrowsAnyAsync<Exception>(() => host.StartAsync(cancellationToken).WaitAsync(HostTimeout, cancellationToken));

            Assert.Same(adapterCheck.Failure, exception);
            Assert.Equal(new[] { AdapterCheck }, checkLog.Checks);
            Assert.False(sentinelLog.WasCreated);
        }

        [Fact(Timeout = 60000)]
        public async Task DIGAdapter_RunsItsDatabaseCheckWhenTheHostStarts_NotWhileItIsBuilt_AndBeforeAnyHostedServiceIsCreated()
        {
            var checkLog = new CheckLog();
            var adapterCheck = new FakeCheck(checkLog, AdapterCheck, new InvalidOperationException("Simulated DIG Adapter database check failure."));
            var sentinelLog = new SentinelLog();

            using var host = BuildDigAdapterHost(adapterCheck, sentinelLog);

            await AssertTheCheckRunsWhenTheHostStartsAsync(host, checkLog, adapterCheck, sentinelLog, TestContext.Current.CancellationToken);
        }

        [Fact(Timeout = 60000)]
        public async Task APIAdapter_RunsItsDatabaseCheckWhenTheHostStarts_NotWhileItIsBuilt_AndBeforeAnyHostedServiceIsCreated()
        {
            var checkLog = new CheckLog();
            var adapterCheck = new FakeCheck(checkLog, AdapterCheck, new InvalidOperationException("Simulated adapter database check failure."));
            var sentinelLog = new SentinelLog();

            using var host = BuildApiAdapterHost(new Dictionary<string, string>(), adapterCheck, new FakeCheck(checkLog, GcapVersionCheck), new FakeCheck(checkLog, GcapObjectsCheck), sentinelLog);

            await AssertTheCheckRunsWhenTheHostStartsAsync(host, checkLog, adapterCheck, sentinelLog, TestContext.Current.CancellationToken);
        }

        [Fact(Timeout = 60000)]
        public async Task APIAdapter_WithTheBatchManifestOn_ChecksTheAdapterDatabaseThenGcapsVersionThenGcapsObjects()
        {
            var checkLog = new CheckLog();
            var gcapObjectsCheck = new FakeCheck(checkLog, GcapObjectsCheck, new InvalidOperationException("Simulated gcap objects check failure."));
            var sentinelLog = new SentinelLog();
            var settings = new Dictionary<string, string> { ["AppSettings:CloudAnalyticsPublisher:EnableBatchManifest"] = "true" };

            using var host = BuildApiAdapterHost(settings, new FakeCheck(checkLog, AdapterCheck), new FakeCheck(checkLog, GcapVersionCheck), gcapObjectsCheck, sentinelLog);
            Assert.Empty(checkLog.Checks);

            var exception = await Assert.ThrowsAnyAsync<Exception>(() => host.StartAsync(TestContext.Current.CancellationToken).WaitAsync(HostTimeout, TestContext.Current.CancellationToken));

            Assert.Same(gcapObjectsCheck.Failure, exception);
            Assert.Equal(new[] { AdapterCheck, GcapVersionCheck, GcapObjectsCheck }, checkLog.Checks);
            Assert.False(sentinelLog.WasCreated);
        }

        [Fact(Timeout = 60000)]
        public async Task APIAdapter_WithTheBatchManifestOff_ChecksOnlyTheAdapterDatabase()
        {
            var checkLog = new CheckLog();
            var sentinelLog = new SentinelLog();
            var settings = new Dictionary<string, string> { ["AppSettings:CloudAnalyticsPublisher:EnableBatchManifest"] = "false" };

            using var host = BuildApiAdapterHost(settings, new FakeCheck(checkLog, AdapterCheck), new FakeCheck(checkLog, GcapVersionCheck), new FakeCheck(checkLog, GcapObjectsCheck), sentinelLog);

            // Every check passes, so whether gcap is checked depends only on the switch. A start that is already cancelled stops the host just after the checks, when it next looks at the token, before it creates any hosted service. (The console lifetime the test process gets doesn't look at the token.)
            using var cancelledStart = new CancellationTokenSource();
            await cancelledStart.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.StartAsync(cancelledStart.Token).WaitAsync(HostTimeout, TestContext.Current.CancellationToken));

            Assert.Equal(new[] { AdapterCheck }, checkLog.Checks);
            Assert.False(sentinelLog.WasCreated);
        }

        [Fact]
        public void DIGAdapter_WithAnUnsupportedDatabaseProviderType_FailsWhileTheHostIsBuilt_WithoutRunningTheCheck()
        {
            var checkLog = new CheckLog();
            var sentinelLog = new SentinelLog();

            // A configuration error stops the adapter before a Windows service starts, where a restart couldn't fix it, as before the check moved.
            var exception = Assert.Throws<ArgumentException>(() => BuildDigAdapterHost(new FakeCheck(checkLog, AdapterCheck), sentinelLog, new Dictionary<string, string> { ["DatabaseSettings:DatabaseProviderType"] = "Postgres" }));

            Assert.Contains("Unsupported DataAccessProviderType ('Postgres')", exception.Message);

            Assert.Empty(checkLog.Checks);
        }

        [Fact]
        public void APIAdapter_WithAnUnsupportedDatabaseProviderType_FailsWhileTheHostIsBuilt_WithoutRunningTheCheck()
        {
            var checkLog = new CheckLog();
            var sentinelLog = new SentinelLog();
            var settings = new Dictionary<string, string> { ["DatabaseSettings:DatabaseProviderType"] = "Postgres" };

            var exception = Assert.Throws<ArgumentException>(() => BuildApiAdapterHost(settings, new FakeCheck(checkLog, AdapterCheck), new FakeCheck(checkLog, GcapVersionCheck), new FakeCheck(checkLog, GcapObjectsCheck), sentinelLog));

            Assert.Contains("Unsupported DataAccessProviderType ('Postgres')", exception.Message);

            Assert.Empty(checkLog.Checks);
        }
    }
}
