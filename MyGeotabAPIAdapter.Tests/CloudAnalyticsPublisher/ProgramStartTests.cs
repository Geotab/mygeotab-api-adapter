using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Coordination;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Startup;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using PublisherProgram = MyGeotabAPIAdapter.CloudAnalyticsPublisher.Program;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// What the publisher's entry point does when its host can't be built: as a Windows service it reports the refusal
    /// through the refusal host, so that the service manager sees the service stop with exit code 1 and restarts it;
    /// anywhere else, or when the host was built and its run failed, it logs the failure and exits 1 as before. A refusal
    /// is logged once.
    /// </summary>
    public class ProgramStartTests
    {
        sealed class RecordingRefusalHost
        {
            public List<string> Reasons { get; } = [];
            public Exception Failure { get; init; }
            /// <summary>The capture whose lines are taken when the refusal host is called, or null.</summary>
            public LogLineCapture Capture { get; init; }
            /// <summary>The capture's lines as they were when the refusal host was called.</summary>
            public IReadOnlyList<string> LinesWhenCalled { get; private set; } = [];

            public Task<int> RunAsync(string reason)
            {
                Reasons.Add(reason);
                LinesWhenCalled = Capture?.Lines ?? [];
                return Failure != null ? Task.FromException<int>(Failure) : Task.FromResult(PublisherExitCodes.StartupRefused);
            }
        }

        sealed class RecordingLifetime : IHostApplicationLifetime
        {
            public CancellationToken ApplicationStarted => CancellationToken.None;
            public CancellationToken ApplicationStopping => CancellationToken.None;
            public CancellationToken ApplicationStopped => CancellationToken.None;
            public void StopApplication() { }
        }

        /// <summary>
        /// A host that was built, but whose run fails as it starts.
        /// </summary>
        sealed class FailingHost : IHost
        {
            public IServiceProvider Services { get; } = new ServiceCollection()
                .AddSingleton<IPublisherStopper>(new PublisherStopper(new RecordingLifetime()))
                .BuildServiceProvider();
            public Task StartAsync(CancellationToken cancellationToken = default) => throw new InvalidOperationException("The run failed.");
            public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
            public void Dispose() { }
        }

        static string UniqueRefusal() => $"The publisher's settings aren't valid ({Guid.NewGuid():N}).";

        [Fact]
        public async Task AsAWindowsService_ARefusedSetting_IsReportedThroughTheRefusalHost()
        {
            var message = UniqueRefusal();
            var refusalHost = new RecordingRefusalHost();
            using var capture = new LogLineCapture(typeof(PublisherProgram));

            var exitCode = await PublisherProgram.RunAsync(() => throw new StartupRefusedException(message), true, refusalHost.RunAsync);

            Assert.Equal(PublisherExitCodes.StartupRefused, exitCode);
            Assert.Equal(new[] { message }, refusalHost.Reasons);
            // The refusal host's stopper logs the refusal; logging it here too would log it twice.
            Assert.DoesNotContain(capture.Lines, line => line.Contains(message));
        }

        [Fact]
        public async Task AsAWindowsService_ARefusalWrappedByTheHost_IsReportedWithItsMessage()
        {
            var message = UniqueRefusal();
            var refusalHost = new RecordingRefusalHost();

            var exitCode = await PublisherProgram.RunAsync(() => throw new InvalidOperationException("Building the host failed.", new StartupRefusedException(message)), true, refusalHost.RunAsync);

            Assert.Equal(PublisherExitCodes.StartupRefused, exitCode);
            Assert.Equal(new[] { message }, refusalHost.Reasons);
        }

        [Fact]
        public async Task AsAWindowsService_AnUnreadableSettingsFile_IsLoggedThenReportedThroughTheRefusalHost()
        {
            var message = $"Could not parse the JSON file ({Guid.NewGuid():N}).";
            using var capture = new LogLineCapture(typeof(PublisherProgram));
            var refusalHost = new RecordingRefusalHost { Capture = capture };

            var exitCode = await PublisherProgram.RunAsync(() => throw new InvalidDataException(message), true, refusalHost.RunAsync);

            Assert.Equal(PublisherExitCodes.StartupRefused, exitCode);
            Assert.Equal(new[] { PublisherProgram.HostNotBuiltReason }, refusalHost.Reasons);
            Assert.Single(capture.Lines, line => line.StartsWith("ERROR|", StringComparison.Ordinal) && line.Contains(message));
            // Logged before the refusal host was called, so that its reason's "see the error above" holds.
            Assert.Single(refusalHost.LinesWhenCalled, line => line.StartsWith("ERROR|", StringComparison.Ordinal) && line.Contains(message));
        }

        [Fact]
        public async Task NotAsAWindowsService_AHostThatCantBeBuilt_IsLoggedAndExitsOneWithoutTheRefusalHost()
        {
            var message = UniqueRefusal();
            var refusalHost = new RecordingRefusalHost();
            using var capture = new LogLineCapture(typeof(PublisherProgram));

            var exitCode = await PublisherProgram.RunAsync(() => throw new StartupRefusedException(message), false, refusalHost.RunAsync);

            Assert.Equal(PublisherExitCodes.StartupRefused, exitCode);
            Assert.Empty(refusalHost.Reasons);
            Assert.Equal(new[] { $"ERROR|The Cloud Analytics Publisher can't start. {message}" }, capture.Lines.Where(line => line.Contains(message)));
        }

        [Fact]
        public async Task AsAWindowsService_ARunThatFailsAfterTheHostWasBuilt_IsNotReportedThroughTheRefusalHost()
        {
            var refusalHost = new RecordingRefusalHost();

            var exitCode = await PublisherProgram.RunAsync(() => new FailingHost(), true, refusalHost.RunAsync);

            Assert.Equal(PublisherExitCodes.StartupRefused, exitCode);
            Assert.Empty(refusalHost.Reasons);
        }

        [Fact]
        public async Task AsAWindowsService_ARefusalHostThatFails_LogsTheRefusalAndExitsOne()
        {
            var message = UniqueRefusal();
            var failure = $"The service manager couldn't be reached ({Guid.NewGuid():N}).";
            var refusalHost = new RecordingRefusalHost { Failure = new InvalidOperationException(failure) };
            using var capture = new LogLineCapture(typeof(PublisherProgram));

            var exitCode = await PublisherProgram.RunAsync(() => throw new StartupRefusedException(message), true, refusalHost.RunAsync);

            Assert.Equal(PublisherExitCodes.StartupRefused, exitCode);
            Assert.Single(refusalHost.Reasons);
            Assert.Equal(new[] { $"ERROR|The Cloud Analytics Publisher can't start. {message}" }, capture.Lines.Where(line => line.Contains(message)));
            Assert.Single(capture.Lines, line => line.StartsWith("ERROR|", StringComparison.Ordinal) && line.Contains(failure));
        }
    }
}
