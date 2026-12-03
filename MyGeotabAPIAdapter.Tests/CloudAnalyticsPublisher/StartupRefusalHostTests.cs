using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Coordination;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.Versioning;
using System.ServiceProcess;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using PublisherProgram = MyGeotabAPIAdapter.CloudAnalyticsPublisher.Program;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The refusal host, which reports a start refused before the publisher's host could be built: run under a console
    /// lifetime in place of the Windows service's, it waits its delay, refuses the start with exit code 1, hands that code
    /// to the reporter once, logs the reason once, and stops by itself; stopped during the delay, it logs the reason once
    /// and exits 0 without refusing. Under a lifetime that is a <see cref="ServiceBase"/>, as the Windows service's is, the
    /// program's reporter hands exit code 1 to it.
    /// </summary>
    public class StartupRefusalHostTests
    {
        static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
        static readonly Type RefusalService = typeof(StartupRefusalHost).GetNestedType("RefusalService", BindingFlags.NonPublic);

        /// <summary>
        /// A hosted service registered before the refusal host's own: completes <see cref="Started"/> once the host has
        /// started, and so every hosted service's start has returned, and stops the host when asked.
        /// </summary>
        sealed class HostStarted : IHostedService
        {
            readonly TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public IHostApplicationLifetime Lifetime { get; set; }
#pragma warning disable VSTHRD003 // Avoid awaiting foreign Tasks: completed by this service, once its host has started.
            public Task Started => started.Task;
#pragma warning restore VSTHRD003 // Avoid awaiting foreign Tasks

            public Task StartAsync(CancellationToken cancellationToken)
            {
                Lifetime.ApplicationStarted.Register(() => started.TrySetResult());
                return Task.CompletedTask;
            }

            public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        }

        /// <summary>
        /// A host lifetime that is a <see cref="ServiceBase"/>, as the Windows service's is, but connects to no service
        /// manager: it starts and stops at once.
        /// </summary>
        [SupportedOSPlatform("windows")]
        sealed class ServiceHostLifetime : ServiceBase, IHostLifetime
        {
            public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
            public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        }

        static IHostBuilder ConsoleHostBuilder() => new HostBuilder().UseConsoleLifetime(options => options.SuppressStatusMessages = true);

        static IHostBuilder ConsoleHostBuilder(HostStarted hostStarted) => ConsoleHostBuilder()
            .ConfigureServices(services => services.AddHostedService(serviceProvider =>
            {
                hostStarted.Lifetime = serviceProvider.GetRequiredService<IHostApplicationLifetime>();
                return hostStarted;
            }));

        static string UniqueReason() => $"DatabaseSettings:DatabaseProviderType isn't valid ({Guid.NewGuid():N}).";

        [Fact]
        public async Task RunAsync_RefusesWithExitCodeOneReportsItOnceAndStopsByItself()
        {
            var reason = UniqueReason();
            var reported = new List<int>();
            using var capture = new LogLineCapture(typeof(PublisherStopper), RefusalService);

            // Nothing asks this host to stop: the run ends only because the refusal stops it.
            var exitCode = await StartupRefusalHost.RunAsync(ConsoleHostBuilder(), reason, _ => reported.Add, TimeSpan.Zero, TimeProvider.System).WaitAsync(Timeout, TestContext.Current.CancellationToken);

            Assert.Equal(PublisherExitCodes.StartupRefused, exitCode);
            Assert.Equal(new[] { PublisherExitCodes.StartupRefused }, reported);
            Assert.Equal(new[] { $"ERROR|The Cloud Analytics Publisher can't start. {reason}" }, capture.Lines.Where(line => line.Contains(reason)));
        }

        [Fact]
        public async Task RunAsync_WithNoReporter_StillRefusesWithExitCodeOne()
        {
            var exitCode = await StartupRefusalHost.RunAsync(ConsoleHostBuilder(), "The settings couldn't be read.", _ => null, TimeSpan.Zero, TimeProvider.System).WaitAsync(Timeout, TestContext.Current.CancellationToken);

            Assert.Equal(PublisherExitCodes.StartupRefused, exitCode);
        }

        [Fact]
        public async Task RunAsync_RefusesOnlyOnceTheDelayHasElapsed()
        {
            var reason = UniqueReason();
            var reported = new List<int>();
            var clock = new FakeTimeProvider();
            var delay = TimeSpan.FromSeconds(2);
            var hostStarted = new HostStarted();
            using var capture = new LogLineCapture(typeof(PublisherStopper), RefusalService);

            var run = StartupRefusalHost.RunAsync(ConsoleHostBuilder(hostStarted), reason, _ => reported.Add, delay, clock);
            await hostStarted.Started.WaitAsync(Timeout, TestContext.Current.CancellationToken);

            // The fake clock's timers fire inside Advance, so a refusal due by now would have been reported already.
            clock.Advance(delay - TimeSpan.FromTicks(1));
            Assert.Empty(reported);
            Assert.False(run.IsCompleted);
            Assert.DoesNotContain(capture.Lines, line => line.Contains(reason));

            clock.Advance(TimeSpan.FromTicks(1));
            var exitCode = await run.WaitAsync(Timeout, TestContext.Current.CancellationToken);

            Assert.Equal(PublisherExitCodes.StartupRefused, exitCode);
            Assert.Equal(new[] { PublisherExitCodes.StartupRefused }, reported);
            Assert.Equal(new[] { $"ERROR|The Cloud Analytics Publisher can't start. {reason}" }, capture.Lines.Where(line => line.Contains(reason)));
        }

        [Fact]
        public async Task RunAsync_StoppedDuringTheDelay_ExitsZeroLogsTheReasonOnceAndNeverReports()
        {
            var reason = UniqueReason();
            var reported = new List<int>();
            var clock = new FakeTimeProvider();
            var delay = TimeSpan.FromSeconds(2);
            var hostStarted = new HostStarted();
            using var capture = new LogLineCapture(typeof(PublisherStopper), RefusalService);

            var run = StartupRefusalHost.RunAsync(ConsoleHostBuilder(hostStarted), reason, _ => reported.Add, delay, clock);
            await hostStarted.Started.WaitAsync(Timeout, TestContext.Current.CancellationToken);

            // An operator stops the service during the delay.
            hostStarted.Lifetime.StopApplication();
            var exitCode = await run.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            // Nothing of the refusal is left to run once the host has stopped.
            clock.Advance(delay);

            Assert.Equal(PublisherExitCodes.Success, exitCode);
            Assert.Empty(reported);
            Assert.Equal(new[] { $"ERROR|The Cloud Analytics Publisher can't start. {reason}" }, capture.Lines.Where(line => line.Contains(reason)));
        }

        [Fact]
        [SupportedOSPlatform("windows")]
        public async Task RunAsync_UnderAServiceBaseLifetime_HandsExitCodeOneToTheService()
        {
            Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows's service lifetime.");
            using var serviceHostLifetime = new ServiceHostLifetime();
            var hostBuilder = new HostBuilder().ConfigureServices(services => services.AddSingleton<IHostLifetime>(serviceHostLifetime));

            var exitCode = await StartupRefusalHost.RunAsync(hostBuilder, UniqueReason(), serviceProvider => PublisherProgram.WindowsServiceExitCodeReporter(serviceProvider.GetRequiredService<IHostLifetime>()), TimeSpan.Zero, TimeProvider.System).WaitAsync(Timeout, TestContext.Current.CancellationToken);

            Assert.Equal(PublisherExitCodes.StartupRefused, exitCode);
            Assert.Equal(PublisherExitCodes.StartupRefused, serviceHostLifetime.ExitCode);
        }
    }
}
