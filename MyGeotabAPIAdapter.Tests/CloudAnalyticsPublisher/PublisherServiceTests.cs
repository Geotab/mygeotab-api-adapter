using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Coordination;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Startup;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The service's start-up sequence and shutdown on fake steps: the steps run in order, the working directory first, a
    /// refusal at any step exits with code 1 and takes nothing after it (no lease before the checks pass), and every stop,
    /// a stop at once included, stops the coordinator before it releases the lease, and releases the working directory's
    /// lock last.
    /// </summary>
    public class PublisherServiceTests
    {
        static PublisherSettings Settings(params (string Key, string Value)[] extra)
        {
            var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "publisher-tests"));
            var values = new Dictionary<string, string>
            {
                ["DatabaseSettings:DatabaseProviderType"] = "SQLServer",
                ["DatabaseSettings:DatabaseConnectionString"] = "Server=db.example;Database=geotabadapterdb;User Id=publisher;Password=Secret-Value-7",
                ["PublisherSettings:Destination:Type"] = "Local",
                ["PublisherSettings:Destination:Local:RootPath"] = Path.Combine(root, "out"),
            };
            foreach (var (key, value) in extra)
            {
                values[key] = value;
            }
            return PublisherSettingsReader.Read(new ConfigurationBuilder().AddInMemoryCollection(values).Build(), Path.Combine(root, "bin"));
        }

        sealed class FakeLifetime : IHostApplicationLifetime
        {
            public CancellationToken ApplicationStarted => CancellationToken.None;
            public CancellationToken ApplicationStopping => CancellationToken.None;
            public CancellationToken ApplicationStopped => CancellationToken.None;
            public int StopRequests { get; private set; }
            public void StopApplication() => StopRequests++;
        }

        /// <summary>
        /// Steps that record their calls, in one list with the lease's release and the coordinator's stop.
        /// </summary>
        sealed class FakeSteps(List<string> calls) : IStartupSteps, IPublisherLeaseStore, IAsyncDisposable
        {
            public Exception WorkingDirectoryFailure { get; init; }
            public Exception VersionsFailure { get; init; }

            sealed class Release(List<string> calls) : IDisposable
            {
                public void Dispose() => calls.Add("working directory released");
            }

            public IDisposable PrepareWorkingDirectory()
            {
                calls.Add("working directory");
                if (WorkingDirectoryFailure != null)
                {
                    throw WorkingDirectoryFailure;
                }
                return new Release(calls);
            }
            public Exception DatabaseFailure { get; init; }
            public Exception LeaseFailure { get; init; }
            public Exception CoordinatorFailure { get; init; }
            public Exception DestinationFailure { get; init; }

            public string CheckDatabaseVersions()
            {
                calls.Add("versions");
                if (VersionsFailure != null)
                {
                    throw VersionsFailure;
                }
                return "5.3.0.0";
            }

            public Task<string> CheckDatabaseAsync(CancellationToken cancellationToken)
            {
                calls.Add("database");
                return DatabaseFailure != null ? Task.FromException<string>(DatabaseFailure) : Task.FromResult("my_fleet");
            }

            public async Task<PublisherLease> TakeLeaseAsync(CancellationToken cancellationToken)
            {
                calls.Add("lease");
                if (LeaseFailure != null)
                {
                    throw LeaseFailure;
                }
                var lease = new PublisherLease(this);
                await lease.TakeAsync(new PublisherIdentity(Guid.NewGuid(), "PUBLISHER-A", 1, "5.3.0.0"), false, cancellationToken);
                return lease;
            }

            public Task<IAsyncDisposable> StartCoordinatorAsync(PublisherLease lease, CancellationToken cancellationToken)
            {
                calls.Add("coordinator");
                return CoordinatorFailure != null ? Task.FromException<IAsyncDisposable>(CoordinatorFailure) : Task.FromResult<IAsyncDisposable>(this);
            }

            public Task<IDestination> PrepareDestinationAsync(CancellationToken cancellationToken)
            {
                calls.Add("destination");
                return DestinationFailure != null ? Task.FromException<IDestination>(DestinationFailure) : Task.FromResult<IDestination>(null);
            }

            public ValueTask DisposeAsync()
            {
                calls.Add("coordinator stopped");
                return ValueTask.CompletedTask;
            }

            public Task<LeaseTakeResult> TakeAsync(PublisherIdentity identity, bool allowOtherMachine, CancellationToken cancellationToken) => Task.FromResult(new LeaseTakeResult(LeaseTakeOutcome.Taken, null));

            public Task<bool> ReleaseAsync(Guid leaseId, CancellationToken cancellationToken)
            {
                calls.Add("release");
                return Task.FromResult(true);
            }

            public Task<bool> HeartbeatAsync(Guid leaseId, CancellationToken cancellationToken) => throw new NotSupportedException();
            public Task<CoordinatorState> ReadCoordinatorStateAsync(Guid leaseId, CancellationToken cancellationToken) => throw new NotSupportedException();
            public Task<bool> AcknowledgeAsync(Guid leaseId, Guid requestId, CancellationToken cancellationToken) => throw new NotSupportedException();
            public Task<bool> SetAckOverdueAsync(Guid leaseId, CancellationToken cancellationToken) => throw new NotSupportedException();
            public Task<bool> ClearAckOverdueAsync(Guid leaseId, CancellationToken cancellationToken) => throw new NotSupportedException();
        }

        /// <summary>
        /// Builds the cycle it's given, recording the context.
        /// </summary>
        sealed class RecordingCycleFactory(List<string> calls, IPublishCycle cycle) : IPublishCycleFactory
        {
            public PublishingContext Context { get; private set; }

            public IPublishCycle Create(PublishingContext context)
            {
                calls.Add("factory");
                Context = context;
                return cycle;
            }
        }

        sealed class RecordingCycle(List<string> calls, Action<int> onCall = null) : IPublishCycle
        {
            int count;

            public Task<CycleOutcome> RunAsync(CancellationToken cancellationToken)
            {
                calls.Add("cycle");
                onCall?.Invoke(++count);
                return Task.FromResult(CycleOutcome.NothingToDo);
            }
        }

        /// <summary>
        /// Waits, in real time, until the service's work has ended on its own.
        /// </summary>
        static async Task WaitUntilItEndsAsync(BackgroundService service)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (service.ExecuteTask?.IsCompleted != true)
            {
                await Task.Delay(10, timeout.Token);
            }
        }

        /// <summary>
        /// Runs the service until its work ends on its own, as it does after a refusal.
        /// </summary>
        static async Task<int> RunUntilItEndsAsync(FakeSteps steps, List<string> calls, PublisherSettings settings = null)
        {
            var lifetime = new FakeLifetime();
            using var stopper = new PublisherStopper(lifetime);
            using var service = new PublisherService(settings ?? Settings(), steps, new RecordingCycleFactory(calls, new RecordingCycle(calls)), stopper, new ObservableTimeProvider());
            await service.StartAsync(TestContext.Current.CancellationToken);
            await WaitUntilItEndsAsync(service);
            Assert.Equal(1, lifetime.StopRequests);
            return stopper.ExitCode;
        }

        [Fact]
        public async Task ARefusedWorkingDirectoryRefusesTheStartBeforeAnyDatabaseStep()
        {
            var calls = new List<string>();
            var steps = new FakeSteps(calls) { WorkingDirectoryFailure = new StartupRefusedException("Another Cloud Analytics Publisher uses the working directory D:\\work (it holds publisher.lock).") };
            Assert.Equal(PublisherExitCodes.StartupRefused, await RunUntilItEndsAsync(steps, calls));
            Assert.Equal(["working directory"], calls);
        }

        [Fact]
        public async Task AFailedVersionCheckRefusesTheStartBeforeAnythingElse()
        {
            var calls = new List<string>();
            var steps = new FakeSteps(calls) { VersionsFailure = new StartupRefusedException("The adapter database's version couldn't be confirmed.") };
            Assert.Equal(PublisherExitCodes.StartupRefused, await RunUntilItEndsAsync(steps, calls));
            Assert.Equal(["working directory", "versions", "working directory released"], calls);
        }

        [Fact]
        public async Task ARefusedDatabaseCheckTakesNoLease()
        {
            var calls = new List<string>();
            var steps = new FakeSteps(calls) { DatabaseFailure = new StartupRefusedException("The login has no SELECT right on [dbo].[Trips2].") };
            Assert.Equal(PublisherExitCodes.StartupRefused, await RunUntilItEndsAsync(steps, calls));
            Assert.Equal(["working directory", "versions", "database", "working directory released"], calls);
        }

        [Fact]
        public async Task AnUnexpectedFailureBeforeTheCoordinatorRefusesTheStart()
        {
            var calls = new List<string>();
            var steps = new FakeSteps(calls) { DatabaseFailure = new TimeoutException("The database didn't answer.") };
            Assert.Equal(PublisherExitCodes.StartupRefused, await RunUntilItEndsAsync(steps, calls));
            Assert.Equal(["working directory", "versions", "database", "working directory released"], calls);
        }

        [Fact]
        public async Task ARefusedLeaseIsNotReleased()
        {
            var calls = new List<string>();
            var steps = new FakeSteps(calls) { LeaseFailure = new StartupRefusedException("Another Cloud Analytics Publisher holds the lease.") };
            Assert.Equal(PublisherExitCodes.StartupRefused, await RunUntilItEndsAsync(steps, calls));
            Assert.Equal(["working directory", "versions", "database", "lease", "working directory released"], calls);
        }

        [Fact]
        public async Task ACoordinatorThatFailsToStartRefusesTheStartAndReleasesTheLease()
        {
            var calls = new List<string>();
            var steps = new FakeSteps(calls) { CoordinatorFailure = new TimeoutException("The database didn't answer.") };
            Assert.Equal(PublisherExitCodes.StartupRefused, await RunUntilItEndsAsync(steps, calls));
            Assert.Equal(["working directory", "versions", "database", "lease", "coordinator", "release", "working directory released"], calls);
        }

        [Fact]
        public async Task ARefusedDestinationRefusesTheStart_StopsTheCoordinatorAndReleasesTheLease()
        {
            var calls = new List<string>();
            var steps = new FakeSteps(calls) { DestinationFailure = new StartupRefusedException("The destination, S3 bucket amzn-s3-demo-bucket, can't be used: listing it failed: S3 answered 403 AccessDenied.") };
            Assert.Equal(PublisherExitCodes.StartupRefused, await RunUntilItEndsAsync(steps, calls));
            Assert.Equal(["working directory", "versions", "database", "lease", "coordinator", "destination", "coordinator stopped", "release", "working directory released"], calls);
        }

        [Fact]
        public async Task TheStepsRunInOrderThenTheLoopAndAStopStopsTheCoordinatorBeforeTheRelease()
        {
            var calls = new List<string>();
            var time = new ObservableTimeProvider();
            var lifetime = new FakeLifetime();
            using var stopper = new PublisherStopper(lifetime);
            var factory = new RecordingCycleFactory(calls, new RecordingCycle(calls));
            using var service = new PublisherService(Settings(), new FakeSteps(calls), factory, stopper, time);

            await service.StartAsync(TestContext.Current.CancellationToken);
            Assert.Equal(TimeSpan.FromSeconds(60), await time.WaitForTimerAsync());
            time.Advance(TimeSpan.FromSeconds(60));
            Assert.Equal(TimeSpan.FromSeconds(60), await time.WaitForTimerAsync());
            await service.StopAsync(TestContext.Current.CancellationToken);

            Assert.Equal(["working directory", "versions", "database", "lease", "coordinator", "destination", "factory", "cycle", "cycle", "coordinator stopped", "release", "working directory released"], calls);
            Assert.Equal(("my_fleet", "5.3.0.0", DataAccessProviderType.SQLServer, PublisherService.PublisherVersion), (factory.Context.SourceName, factory.Context.AdapterDatabaseVersion, factory.Context.Engine, factory.Context.PublisherVersion));
            Assert.Equal(PublisherExitCodes.Success, stopper.ExitCode);
            Assert.Equal(0, lifetime.StopRequests);
        }

        [Fact]
        public async Task AStopAtOnceStillStopsTheCoordinatorAndReleasesTheLease()
        {
            var calls = new List<string>();
            var lifetime = new FakeLifetime();
            using var stopper = new PublisherStopper(lifetime);
            var cycle = new RecordingCycle(calls, call => stopper.StopAtOnce("Another publisher took the lease."));
            using var service = new PublisherService(Settings(), new FakeSteps(calls), new RecordingCycleFactory(calls, cycle), stopper, new ObservableTimeProvider());

            await service.StartAsync(TestContext.Current.CancellationToken);
            await WaitUntilItEndsAsync(service);

            Assert.Equal(["working directory", "versions", "database", "lease", "coordinator", "destination", "factory", "cycle", "coordinator stopped", "release", "working directory released"], calls);
            Assert.Equal(PublisherExitCodes.StoppedAtOnce, stopper.ExitCode);
            Assert.Equal(1, lifetime.StopRequests);
        }

        [Fact]
        public void TheDestinationIsDescribedWithoutSecrets()
        {
            Assert.Equal("S3 bucket fleet-data in us-east-1, prefix (none), AWS profile (the default credential chain)",
                PublisherService.DescribeDestination(new DestinationSettings(DestinationType.S3, new S3DestinationSettings("fleet-data", null, "us-east-1", null), null, null)));
            Assert.Equal("ADLS Gen2 account fleetlake, file system raw, directory geotab, credential ManagedIdentity, client id 00000000-0000-0000-0000-000000000001",
                PublisherService.DescribeDestination(new DestinationSettings(DestinationType.AdlsGen2, null, new AdlsGen2DestinationSettings("fleetlake", "raw", "geotab", AdlsGen2Credential.ManagedIdentity, "00000000-0000-0000-0000-000000000001", null, null, null), null)));
            Assert.Equal(@"local folder D:\out", PublisherService.DescribeDestination(new DestinationSettings(DestinationType.Local, null, null, new LocalDestinationSettings(@"D:\out"))));
        }

        [Fact]
        public void AnEndpointIsDescribedWithoutAQuery()
        {
            var adls = new AdlsGen2DestinationSettings("fleetlake", "raw", null, AdlsGen2Credential.AzureCli, null, new Uri("https://fleetlake.dfs.core.windows.net/?sv=1&sig=S3CR3T"), new Uri("https://fleetlake.blob.core.windows.net/#frag"), new Uri("https://login.microsoftonline.com/?x=1"));
            Assert.Equal("ADLS Gen2 account fleetlake, file system raw, directory (the root), credential AzureCli, DFS endpoint https://fleetlake.dfs.core.windows.net/, blob endpoint https://fleetlake.blob.core.windows.net/, authority host https://login.microsoftonline.com/",
                PublisherService.DescribeDestination(new DestinationSettings(DestinationType.AdlsGen2, null, adls, null)));
        }

        [Theory]
        [InlineData("PublisherSettings:Reexport:Tables:0", "Trips2", 1)]
        [InlineData("PublisherSettings:Reexport:From", "2026-01-01", 1)]
        [InlineData("PublisherSettings:Reexport:RequestId", "r1", 0)]
        [InlineData("PublisherSettings:Tables:Trips2", "true", 0)]
        public async Task AReexportWithoutARequestId_IsWarnedOfAtTheStart(string key, string value, int warnings)
        {
            var extra = key == "PublisherSettings:Reexport:RequestId" ? new[] { (key, value), ("PublisherSettings:Reexport:Tables:0", "Trips2") } : new[] { (key, value) };
            using var capture = new LogLineCapture(typeof(PublisherService));
            var calls = new List<string>();
            var steps = new FakeSteps(calls) { VersionsFailure = new StartupRefusedException("The adapter database's version couldn't be confirmed.") };

            await RunUntilItEndsAsync(steps, calls, Settings(extra));

            var warned = capture.Lines.Where(line => line.StartsWith("WARN|PublisherSettings:Reexport", StringComparison.Ordinal)).ToList();
            Assert.Equal(warnings, warned.Count);
            if (warnings > 0)
            {
                Assert.Equal("WARN|PublisherSettings:Reexport names tables or a start, but its RequestId is empty, so no re-export is requested and they are ignored. Set a new RequestId to re-export, or clear Reexport:Tables and Reexport:From.", warned[0]);
            }
        }
    }
}
