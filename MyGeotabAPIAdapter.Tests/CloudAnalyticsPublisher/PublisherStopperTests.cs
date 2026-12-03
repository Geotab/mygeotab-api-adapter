using Microsoft.Extensions.Hosting;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Coordination;
using System.Threading;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The publisher's one way of ending itself: a refused start exits 1, a stop at once exits 2, the first reason keeps
    /// its code, and either cancels the stop token and asks the host to stop.
    /// </summary>
    public class PublisherStopperTests
    {
        sealed class RecordingLifetime : IHostApplicationLifetime
        {
            public int StopApplicationCalls { get; private set; }
            public CancellationToken ApplicationStarted => CancellationToken.None;
            public CancellationToken ApplicationStopping => CancellationToken.None;
            public CancellationToken ApplicationStopped => CancellationToken.None;
            public void StopApplication() => StopApplicationCalls++;
        }

        [Fact]
        public void NewStopper_ExitsZeroAndHasNotStopped()
        {
            using var stopper = new PublisherStopper(new RecordingLifetime());
            Assert.Equal(PublisherExitCodes.Success, stopper.ExitCode);
            Assert.False(stopper.StopToken.IsCancellationRequested);
        }

        [Fact]
        public void RefuseStart_ExitsOneCancelsTheStopTokenAndStopsTheHost()
        {
            var lifetime = new RecordingLifetime();
            using var stopper = new PublisherStopper(lifetime);
            stopper.RefuseStart("The gcap schema isn't installed.");
            Assert.Equal(PublisherExitCodes.StartupRefused, stopper.ExitCode);
            Assert.True(stopper.StopToken.IsCancellationRequested);
            Assert.Equal(1, lifetime.StopApplicationCalls);
        }

        [Fact]
        public void StopAtOnce_ExitsTwoCancelsTheStopTokenAndStopsTheHost()
        {
            var lifetime = new RecordingLifetime();
            using var stopper = new PublisherStopper(lifetime);
            stopper.StopAtOnce("Another publisher took the lease.");
            Assert.Equal(PublisherExitCodes.StoppedAtOnce, stopper.ExitCode);
            Assert.True(stopper.StopToken.IsCancellationRequested);
            Assert.Equal(1, lifetime.StopApplicationCalls);
        }

        [Fact]
        public void AStop_ReportsTheFirstReasonsExitCodeOnce()
        {
            var reported = new System.Collections.Generic.List<int>();
            using var stopper = new PublisherStopper(new RecordingLifetime(), reported.Add);
            stopper.RefuseStart("The adapter database's version couldn't be confirmed.");
            stopper.StopAtOnce("Something later.");
            Assert.Equal(new[] { PublisherExitCodes.StartupRefused }, reported);
        }

        [Fact]
        public void TheFirstReasonKeepsItsExitCode()
        {
            var lifetime = new RecordingLifetime();
            using var stopper = new PublisherStopper(lifetime);
            stopper.StopAtOnce("Another publisher took the lease.");
            stopper.RefuseStart("Something later.");
            Assert.Equal(PublisherExitCodes.StoppedAtOnce, stopper.ExitCode);
            Assert.Equal(2, lifetime.StopApplicationCalls);
        }
    }
}
