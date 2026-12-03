using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using System;
using System.Linq;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The publisher's retry back-off: 5 seconds, doubling, capped at 5 minutes, and back to 5 seconds after a success.
    /// </summary>
    public class BackOffTests
    {
        [Fact]
        public void NextDelay_DoublesFromFiveSecondsAndStaysAtTheFiveMinuteCap()
        {
            var backOff = new BackOff();
            var delays = Enumerable.Range(0, 9).Select(_ => backOff.NextDelay().TotalSeconds).ToArray();
            Assert.Equal([5, 10, 20, 40, 80, 160, 300, 300, 300], delays);
            Assert.Equal(9, backOff.ConsecutiveFailures);
        }

        [Fact]
        public void Reset_StartsAgainAtFiveSeconds()
        {
            var backOff = new BackOff();
            backOff.NextDelay();
            backOff.NextDelay();
            backOff.NextDelay();
            backOff.Reset();
            Assert.Equal(0, backOff.ConsecutiveFailures);
            Assert.Equal(TimeSpan.FromSeconds(5), backOff.NextDelay());
            Assert.Equal(TimeSpan.FromSeconds(10), backOff.NextDelay());
        }

        [Fact]
        public void NextDelay_NeverOverflowsHoweverLongTheFailuresLast()
        {
            var backOff = new BackOff();
            for (var failure = 0; failure < 10000; failure++)
            {
                Assert.InRange(backOff.NextDelay(), BackOff.InitialDelay, BackOff.MaximumDelay);
            }
            Assert.Equal(BackOff.MaximumDelay, backOff.NextDelay());
        }
    }
}
