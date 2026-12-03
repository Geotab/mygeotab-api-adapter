using Moq;
using MyGeotabAPIAdapter.Services;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Tests for <see cref="GcapWriterHeartbeatService"/>: it refreshes the heartbeat at each interval, and its stop ends
    /// the refreshes before it marks the rows stopped, so that no refresh follows the stop.
    /// </summary>
    public class GcapWriterHeartbeatServiceTests
    {
        static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

        [Fact]
        public void DefaultHeartbeatInterval_IsTwoMinutes()
        {
            Assert.Equal(TimeSpan.FromMinutes(2), GcapWriterHeartbeatService.DefaultHeartbeatInterval);
        }

        [Fact(Timeout = 30000)]
        public async Task WhileRunning_RefreshesAtEachInterval_AndItsStopMarksTheRowsStoppedAfterTheLastRefresh()
        {
            var calls = new ConcurrentQueue<string>();
            var refreshCount = 0;
            var refreshedTwice = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var reporter = new Mock<IGcapWriterStatusReporter>(MockBehavior.Strict);
            reporter
                .Setup(writerStatusReporter => writerStatusReporter.RefreshHeartbeatsAsync(It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    calls.Enqueue("refresh");
                    if (Interlocked.Increment(ref refreshCount) == 2)
                    {
                        refreshedTwice.TrySetResult();
                    }
                    return Task.CompletedTask;
                });
            reporter
                .Setup(writerStatusReporter => writerStatusReporter.MarkStoppedAsync())
                .Returns(() =>
                {
                    calls.Enqueue("stop");
                    return Task.CompletedTask;
                });
            var service = new GcapWriterHeartbeatService(reporter.Object, TimeSpan.FromMilliseconds(20));

            await service.StartAsync(TestContext.Current.CancellationToken);
            await refreshedTwice.Task.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);
            await service.StopAsync(TestContext.Current.CancellationToken);
            var callsAtStop = calls.ToArray();
            await Task.Delay(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);

            Assert.True(callsAtStop.Count(call => call == "refresh") >= 2);
            Assert.Equal("stop", callsAtStop[^1]);
            Assert.Single(callsAtStop, call => call == "stop");
            Assert.Equal(callsAtStop, calls.ToArray());
        }

        [Fact(Timeout = 30000)]
        public async Task StoppedBeforeTheFirstInterval_RefreshesNothing_AndMarksTheRowsStopped()
        {
            var reporter = new Mock<IGcapWriterStatusReporter>(MockBehavior.Strict);
            reporter.Setup(writerStatusReporter => writerStatusReporter.MarkStoppedAsync()).Returns(Task.CompletedTask);
            var service = new GcapWriterHeartbeatService(reporter.Object, TimeSpan.FromHours(1));

            await service.StartAsync(TestContext.Current.CancellationToken);
            await service.StopAsync(TestContext.Current.CancellationToken);

            reporter.Verify(writerStatusReporter => writerStatusReporter.MarkStoppedAsync(), Times.Once);
            reporter.VerifyNoOtherCalls();
        }
    }
}
