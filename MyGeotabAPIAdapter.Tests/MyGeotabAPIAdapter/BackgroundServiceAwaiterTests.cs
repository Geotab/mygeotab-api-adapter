using Moq;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Services;
using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Tests covering how <see cref="BackgroundServiceAwaiter{T}.WaitForConfiguredIntervalAsync"/> ends its interval delay
    /// early when the service supplies an end-early condition, and how the minimum delay before ending early holds it back.
    /// </summary>
    public class BackgroundServiceAwaiterTests
    {
        // The awaiter checks for a reason to end the delay about once a second, and Task.Delay can complete up to one timer
        // tick before the Stopwatch says it should, so lower bounds allow a tenth of a second.
        static readonly TimeSpan LowerBoundTolerance = TimeSpan.FromMilliseconds(100);

        /// <summary>
        /// Builds a real awaiter over a state machine that reports normal operation, so that only the delay itself, the
        /// end-early condition or cancellation can end a wait.
        /// </summary>
        static BackgroundServiceAwaiter<DiagnosticProcessor2> CreateAwaiter() =>
            new(new Mock<IPrerequisiteServiceChecker<DbOServiceTracking2>>().Object, new RecordingStateMachine());

        /// <summary>
        /// A condition that is met from the start must not end the delay before the minimum delay before ending early has
        /// elapsed, so that a service that keeps meeting it can't run its iterations back to back; once that minimum has
        /// elapsed, it must end the delay long before the configured interval.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task WaitForConfiguredIntervalAsync_WhenTheConditionIsMetFromTheStart_EndsOnceTheMinimumDelayHasElapsed()
        {
            var awaiter = CreateAwaiter();
            var minimumDelayBeforeEndingEarly = TimeSpan.FromSeconds(2);
            var stopwatch = Stopwatch.StartNew();

            await awaiter.WaitForConfiguredIntervalAsync(TimeSpan.FromSeconds(60), DelayIntervalType.Update, TestContext.Current.CancellationToken,
                () => true, minimumDelayBeforeEndingEarly);

            stopwatch.Stop();
            Assert.True(stopwatch.Elapsed >= minimumDelayBeforeEndingEarly - LowerBoundTolerance, $"The wait ended after {stopwatch.Elapsed}, before the minimum delay.");
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), $"The wait ended after {stopwatch.Elapsed}, not soon after the minimum delay.");
        }

        /// <summary>
        /// A condition that is never met must not shorten the delay: the wait lasts the whole configured interval, as it
        /// does without a condition.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task WaitForConfiguredIntervalAsync_WhenTheConditionIsNeverMet_WaitsTheWholeInterval()
        {
            var awaiter = CreateAwaiter();
            var delayTimeSpan = TimeSpan.FromSeconds(3);
            var conditionChecks = 0;
            var stopwatch = Stopwatch.StartNew();

            await awaiter.WaitForConfiguredIntervalAsync(delayTimeSpan, DelayIntervalType.Update, TestContext.Current.CancellationToken,
                () => { conditionChecks++; return false; });

            stopwatch.Stop();
            Assert.True(stopwatch.Elapsed >= delayTimeSpan - LowerBoundTolerance, $"The wait ended after {stopwatch.Elapsed}, before the whole interval.");
            Assert.True(conditionChecks > 0, "The condition was never checked.");
        }

        /// <summary>
        /// A condition that becomes met part-way through the delay must end it at one of the next checks, rather than at the
        /// end of the configured interval. The upper bound leaves room for a loaded machine: the checks run about once a
        /// second, and the interval is a minute.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task WaitForConfiguredIntervalAsync_WhenTheConditionBecomesMetPartWay_EndsSoonAfter()
        {
            var awaiter = CreateAwaiter();
            var conditionMetAfter = TimeSpan.FromSeconds(2);
            var stopwatch = Stopwatch.StartNew();

            await awaiter.WaitForConfiguredIntervalAsync(TimeSpan.FromSeconds(60), DelayIntervalType.Update, TestContext.Current.CancellationToken,
                () => stopwatch.Elapsed >= conditionMetAfter);

            stopwatch.Stop();
            Assert.True(stopwatch.Elapsed >= conditionMetAfter, $"The wait ended after {stopwatch.Elapsed}, before the condition was met.");
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), $"The wait ended after {stopwatch.Elapsed}, not soon after the condition was met.");
        }
    }
}
