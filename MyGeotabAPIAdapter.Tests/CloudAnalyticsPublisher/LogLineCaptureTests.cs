using NLog;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Tests for <see cref="LogLineCapture"/>, which test classes running in parallel use at the same time.
    /// </summary>
    public class LogLineCaptureTests
    {
        sealed class FirstSource { }
        sealed class SecondSource { }

        [Fact]
        public void CapturesStartedAndDisposedConcurrently_EachSeeTheirOwnLine()
        {
            var missed = new ConcurrentBag<string>();
            var sources = new[] { typeof(FirstSource), typeof(SecondSource) };

            Parallel.For(0, 2000, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
            {
                var source = sources[i % sources.Length];
                var message = $"line {i} {Guid.NewGuid():N}";
                using var capture = new LogLineCapture(source);
                LogManager.GetLogger(source.FullName).Info(message);
                if (!capture.Lines.Contains($"INFO|{message}"))
                {
                    missed.Add(message);
                }
            });

            Assert.Empty(missed);
            Assert.DoesNotContain(LogLineCapture.CurrentRules(), rule => sources.Any(source => rule.LoggerNamePattern == source.FullName));
        }
    }
}
