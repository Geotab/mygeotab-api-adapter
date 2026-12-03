using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;
using static MyGeotabAPIAdapter.Tests.PublisherSoakSupport;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The soak's rule for whether a size levels off, on sizes made up for it.
    /// </summary>
    public class PublisherSoakSupportTests
    {
        const long Resolution = PostgreSqlResolutionBytes;
        const long Kilobyte = 1_024;
        const long Megabyte = 1_048_576;

        // One relation's sizes, a sample a minute from minute 40, with rowsPerMinute manifest rows written each minute.
        static List<WindowSample> Series(long rowsPerMinute, params long[] bytes) => SeriesFrom(40, rowsPerMinute, bytes);

        static List<WindowSample> SeriesFrom(int firstMinute, long rowsPerMinute, params long[] bytes) =>
            bytes.Select((size, index) => new WindowSample(firstMinute + index, 1_000_000 + index * rowsPerMinute, [new RelationSize("StreamProgress", "table", size)])).ToList();

        static long[] Steady(int samples, long from, long perMinute) => Enumerable.Range(0, samples).Select(minute => from + minute * perMinute).ToArray();

        // A step of stepBytes on from, after the first `before` of the samples.
        static long[] Step(int samples, int before, long from, long stepBytes) => Enumerable.Range(0, samples).Select(minute => minute < before ? from : from + stepBytes).ToArray();

        // A size churned by the cycles: 150 KB and 470 KB in turn, an hour's window of 25 samples.
        static long[] Alternation() => Enumerable.Range(0, 25).Select(minute => minute % 2 == 0 ? 150 * Kilobyte : 470 * Kilobyte).ToArray();

        static SizeVerdict Verdict(params long[] bytes) => Verdicts(Series(1_000, bytes), Resolution).Single();

        [Fact]
        public void TheConstants_AreNinetyDaysOfTrafficAndOfTime_EachEnginesAllocationStep_AndSixSamplesAThird()
        {
            Assert.Equal(4_050_000, ExtrapolatedManifestRows);
            Assert.Equal(129_600, ExtrapolatedMinutes);
            Assert.Equal(0.10, GrowthLimit);
            Assert.Equal(65_536, ResolutionBytes("PostgreSQL"));
            Assert.Equal(73_728, ResolutionBytes("SQLServer"));
            Assert.Equal(6, MinimumThirdSamples);
        }

        [Fact]
        public void TheTrimmedMean_DropsTheHighestAndLowest_FromThreeOrMore()
        {
            Assert.Equal(2.5, TrimmedMean([4, 1, 3, 2]));
            Assert.Equal(3, TrimmedMean([5, 1, 3]));
            Assert.Equal(8, TrimmedMean([7, 9]));
            Assert.Equal(0, TrimmedMean([]));
        }

        [Fact]
        public void TheNetChange_CountsAStepOnce_AndASawtoothsTeethCancel()
        {
            Assert.Equal(8, NetChange([1, 1, 1, 9, 9, 9]));
            Assert.Equal(0, NetChange([10, 50, 10, 50, 10, 50, 10, 50, 10]));
            Assert.Equal(0, NetChange([7]));
        }

        [Fact]
        public void TheSwing_IsTheMedianThirdsRangeAboutItsOwnLine()
        {
            var minutes = Enumerable.Range(36, 25).Select(minute => (double)minute).ToList();
            static List<double> Doubles(long[] bytes) => bytes.Select(size => (double)size).ToList();

            Assert.Equal(0, Swing(Doubles(Steady(25, 300 * Kilobyte, 8 * Kilobyte)), minutes), 6);
            Assert.Equal(405_699.047619, Swing(Doubles(Alternation()), minutes), 6);
            // A step inside the middle third swings that third alone, and the median of three passes it over.
            Assert.Equal(0, Swing(Doubles(Step(25, 12, Megabyte, 10 * Megabyte)), minutes), 6);
        }

        [Fact]
        public void TheSwingAndTheRates_FollowTheSamplesMinutes_NotTheirOrder()
        {
            // Samples a cycle apart, so unevenly spaced in minutes, of a size growing 10 KB a minute: it lies on its line in
            // time, though not against the samples' order (a fit against the order swings 6 KB), and its rate is 10 KB a
            // minute however the samples fall (the thirds' minutes are 17.07 apart, their order 17).
            var minutes = Enumerable.Range(0, 25).Select(index => 36 + index + index % 4 * 0.2).ToList();
            var samples = minutes.Select((minute, index) => new WindowSample(minute, 1_000_000 + index * 1_000, [new RelationSize("StreamProgress", "table", (long)Math.Round(300 * Kilobyte + 10 * Kilobyte * (minute - 36)))])).ToList();

            var verdict = Verdicts(samples, Resolution).Single();

            Assert.InRange(verdict.SwingBytes, 0, 2);
            Assert.Equal(10 * Kilobyte, verdict.BytesPerMinute, 0);
            Assert.False(verdict.Passes);
        }

        [Fact]
        public void ASizeThatHolds_OrShrinks_LevelsOff()
        {
            Assert.True(Verdict(81_920, 81_920, 81_920, 81_920).Passes);
            Assert.True(Verdict(819_200, 655_360, 491_520, 327_680).Passes);
        }

        [Fact]
        public void ASizeChurnedByTheCycles_LevelsOff()
        {
            var alternation = Verdict(Alternation());
            Assert.Equal(0, alternation.NetChangeBytes);
            Assert.Equal(405_699.047619, alternation.ThresholdBytes, 6);
            Assert.True(alternation.Passes);

            // The worst arrangement of two levels: 3 high and 5 low in the first third, 5 high and 3 low in the last. Their
            // medians are 320 KB apart; their trimmed means 106.7 KB, under the swing.
            var (low, high) = (150 * Kilobyte, 470 * Kilobyte);
            var worst = new[] { low, low, high, low, high, low, high, low }.Concat(Alternation().Skip(8).Take(9)).Concat([high, low, high, high, low, high, low, high]).ToArray();
            var arranged = Verdict(worst);
            Assert.Equal(320 * Kilobyte / 3.0, arranged.NetChangeBytes, 6);
            Assert.True(arranged.NetChangeBytes < arranged.SwingBytes);
            Assert.True(arranged.Passes);

            // A renewal: one, two, one, two, one, two and three times 230 KB, round and round.
            var renewal = Enumerable.Range(0, 25).Select(minute => new long[] { 1, 2, 1, 2, 1, 2, 3 }[minute % 7] * 230 * Kilobyte).ToArray();
            Assert.True(Verdict(renewal).Passes);
        }

        [Fact]
        public void SteadyGrowth_FailsAboveTheFloor_AndPassesBelowIt()
        {
            var six = Verdict(Steady(25, 300 * Kilobyte, 6 * Kilobyte));
            Assert.Equal(102 * Kilobyte, six.NetChangeBytes, 6);
            Assert.False(six.Passes);
            var three = Verdict(Steady(25, 300 * Kilobyte, 3 * Kilobyte));
            Assert.Equal(51 * Kilobyte, three.NetChangeBytes, 6);
            Assert.True(three.Passes);
        }

        [Fact]
        public void GrowthOnTopOfAChurn_FailsAboveTheSwing_AndPassesBelowIt()
        {
            var fast = Verdict(Alternation().Select((size, minute) => size + 32 * Kilobyte * minute).ToArray());
            Assert.Equal(544 * Kilobyte, fast.NetChangeBytes, 6);
            Assert.False(fast.Passes);
            // The churn's blind spot: 8 KB a minute rises 136 KB between the thirds, under the 396 KB swing.
            var slow = Verdict(Alternation().Select((size, minute) => size + 8 * Kilobyte * minute).ToArray());
            Assert.Equal(136 * Kilobyte, slow.NetChangeBytes, 6);
            Assert.True(slow.Passes);
        }

        [Theory]
        [InlineData(2, 1_747_626.667)]
        [InlineData(4, 5_242_880)]
        [InlineData(5, 6_990_506.667)]
        [InlineData(12, 10_485_760)]
        [InlineData(20, 6_990_506.667)]
        [InlineData(21, 5_242_880)]
        [InlineData(22, 3_495_253.333)]
        public void AStep_OnMoreThanOneSampleOfEitherThird_DoesNotLevelOff(int before, double netChange)
        {
            // A 10 MB step in the 25 samples of an hour's window: a third's level takes it in proportion to the samples past
            // it, the highest and lowest left out.
            var verdict = Verdict(Step(25, before, Megabyte, 10 * Megabyte));

            Assert.Equal(netChange, verdict.NetChangeBytes, 3);
            Assert.False(verdict.Passes);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(24)]
        public void AStep_PresentFromTheSecondSample_OrInTheLastAlone_LevelsOff(int before)
        {
            // Early, the size grew before the window and held through it; in the last sample alone, the rule's blind spot.
            var verdict = Verdict(Step(25, before, Megabyte, 10 * Megabyte));

            Assert.Equal(0, verdict.NetChangeBytes);
            Assert.True(verdict.Passes);
        }

        [Fact]
        public void ALateRamp_DoesNotLevelOff_UnlessOnlyInTheLastSample()
        {
            // A megabyte a minute from the 19th of 25 samples.
            Assert.Equal(3.5 * Megabyte, Verdict(Enumerable.Range(0, 25).Select(minute => Megabyte + Math.Max(0, minute - 17) * Megabyte).ToArray()).NetChangeBytes);
            Assert.False(Verdict(Enumerable.Range(0, 25).Select(minute => Megabyte + Math.Max(0, minute - 17) * Megabyte).ToArray()).Passes);
            // From the 24th: the last two samples.
            var lastTwo = Verdict(Enumerable.Range(0, 25).Select(minute => Megabyte + Math.Max(0, minute - 22) * Megabyte).ToArray());
            Assert.Equal(Megabyte / 6.0, lastTwo.NetChangeBytes, 3);
            Assert.False(lastTwo.Passes);
            Assert.True(Verdict(Enumerable.Range(0, 25).Select(minute => Megabyte + Math.Max(0, minute - 23) * Megabyte).ToArray()).Passes);
        }

        [Fact]
        public void AStraySample_DoesNotHideSteadyGrowthBesideIt_NorFailAFlatSize_ButTwoAreAChange()
        {
            // 6 KB a minute with one 4 MB sample at the window's second minute, which the first third's trimmed mean drops.
            var growing = Steady(25, 102_400, 6_144);
            growing[1] = 4 * Megabyte;
            var verdict = Verdict(growing);
            Assert.Equal(16 * 6_144, verdict.NetChangeBytes, 6);
            Assert.Equal(16 * 6_144 / 17.0, verdict.BytesPerMinute, 6);
            Assert.False(verdict.Passes);

            var flat = Enumerable.Repeat(300 * Kilobyte, 25).ToArray();
            flat[20] = 4 * Megabyte;
            Assert.Equal(0, Verdict(flat).NetChangeBytes);
            Assert.True(Verdict(flat).Passes);

            flat[22] = 4 * Megabyte;
            Assert.False(Verdict(flat).Passes);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(7)]
        [InlineData(10)]
        [InlineData(14)]
        [InlineData(20)]
        public void AnExtentStep_AnywhereInTheWindow_LevelsOff(int at)
        {
            var verdict = Verdict(Step(21, at, 143_360, Resolution));

            Assert.InRange(verdict.NetChangeBytes, 0, Resolution);
            Assert.True(verdict.Passes);
        }

        [Fact]
        public void AnExtentStepMidWindow_ExtrapolatesPastATenth_SoTheResolutionIsWhatPassesIt()
        {
            // The whole step between the thirds, 14 minutes apart: about 600 MB over 90 days.
            var verdict = Verdict(Step(21, 10, 143_360, Resolution));

            Assert.Equal(Resolution, verdict.NetChangeBytes);
            Assert.Equal(Resolution / 14.0, verdict.BytesPerMinute, 9);
            Assert.True(verdict.ProjectedByTimeBytes > GrowthLimit * verdict.MedianBytes);
            Assert.True(verdict.Passes);
        }

        [Theory]
        [InlineData(7)]
        [InlineData(10)]
        [InlineData(14)]
        public void SqlServersFirstAllocation_BetweenTheThirds_LevelsOff_WhereAnExtentsResolutionWouldFailIt(int at)
        {
            // An allocation map page and an extent, from nothing, with the first third still empty and the last third all
            // allocated, so the net change is the whole step.
            var bytes = Step(21, at, 0, 73_728);

            Assert.Equal(73_728, Verdicts(Series(1_000, bytes), ResolutionBytes("SQLServer")).Single().NetChangeBytes);
            Assert.True(Verdicts(Series(1_000, bytes), ResolutionBytes("SQLServer")).Single().Passes);
            Assert.False(Verdicts(Series(1_000, bytes), PostgreSqlResolutionBytes).Single().Passes);
        }

        [Theory]
        [InlineData(3)]
        [InlineData(18)]
        public void SqlServersFirstAllocation_InPartOfAThird_CountsInPart(int at)
        {
            var verdict = Verdicts(Series(1_000, Step(21, at, 0, 73_728)), PostgreSqlResolutionBytes).Single();

            Assert.Equal(73_728 * 0.4, verdict.NetChangeBytes, 6);
            Assert.True(verdict.Passes);
        }

        [Fact]
        public void APageStepInAShortWindow_LevelsOff()
        {
            Assert.True(Verdict(24_576, 24_576, 32_768, 32_768, 32_768).Passes);
        }

        [Fact]
        public void SteadyGrowthOfMoreThanAnExtentInTheWindow_PastATenthOverNinetyDays_DoesNotLevelOff()
        {
            // A page a minute for 20 minutes: 112 KB between the thirds, over a gigabyte in 90 days.
            var verdict = Verdict(Steady(21, 1_048_576, 8_192));

            Assert.Equal(14 * 8_192, verdict.NetChangeBytes, 3);
            Assert.Equal(8_192, verdict.BytesPerMinute, 3);
            Assert.False(verdict.Passes);
        }

        [Fact]
        public void SteadyGrowthPastAnExtentThatStaysUnderATenthOverNinetyDays_LevelsOff()
        {
            // A 16 GB table growing a page a minute: about 1 GB in 90 days, under a tenth.
            var verdict = Verdict(Steady(21, 17_179_869_184, 8_192));

            Assert.True(verdict.NetChangeBytes > Resolution);
            Assert.True(verdict.Passes);
        }

        [Fact]
        public void TheGrowth_IsTheLargerOfNinetyDaysOfTrafficAndNinetyDaysOfTime()
        {
            // A byte a manifest row, ten rows a minute: 4.05 MB over 90 days of traffic, 1.3 MB over 90 days of time.
            var slow = Verdicts(Series(10, Steady(21, 10_000_000, 10)), Resolution).Single();
            Assert.Equal(4_050_000, slow.ProjectedByTrafficBytes, 3);
            Assert.Equal(1_296_000, slow.ProjectedByTimeBytes, 3);

            // A table at a million rows a minute, growing a page a minute with the cycles, not the rows: the time
            // projection, a gigabyte, fails it, where the traffic's, 33 KB, would have passed it.
            var cycles = Verdicts(Series(1_000_000, Steady(21, 1_048_576, 8_192)), Resolution).Single();
            Assert.True(cycles.ProjectedByTrafficBytes < GrowthLimit * cycles.MedianBytes);
            Assert.False(cycles.Passes);

            // A 12 GB table at ten rows a minute, growing 500 B a manifest row: the traffic projection, 2 GB, fails it,
            // where the time's, 648 MB, would have passed it.
            var traffic = Verdicts(Series(10, Steady(21, 12_000_000_000, 5_000)), Resolution).Single();
            Assert.Equal(2_025_000_000, traffic.ProjectedByTrafficBytes, 1);
            Assert.Equal(648_000_000, traffic.ProjectedByTimeBytes, 1);
            Assert.True(traffic.ProjectedByTimeBytes < GrowthLimit * traffic.MedianBytes);
            Assert.True(traffic.NetChangeBytes > Resolution);
            Assert.False(traffic.Passes);

            // No manifest rows between the thirds: time alone decides.
            var idle = Verdicts(Series(0, Steady(21, 1_048_576, 8_192)), Resolution).Single();
            Assert.Equal(0, idle.ProjectedByTrafficBytes);
            Assert.False(idle.Passes);
        }

        [Fact]
        public void ASizeGrowingFromNothing_ByMoreThanAnExtent_DoesNotLevelOff()
        {
            var verdict = Verdict(0, 0, 0, 65_536, 131_072, 196_608, 262_144);

            Assert.Equal(229_376, verdict.NetChangeBytes);
            Assert.False(verdict.Passes);
        }

        [Theory]
        [InlineData(6, false)]
        [InlineData(15, false)]
        [InlineData(18, true)]
        [InlineData(25, true)]
        public void AVerdictCounts_OnlyWithSixSamplesAThird(int samples, bool judged)
        {
            Assert.Equal(judged, Verdict(Enumerable.Repeat(100 * Kilobyte, samples).ToArray()).Judged);
        }

        [Fact]
        public void EachVerdictsFloor_IsItsThresholdBetweenTheThirds()
        {
            var steady = Verdicts(SeriesFrom(36, 5_000, Enumerable.Repeat(300 * Kilobyte, 25).ToArray()), Resolution).Single();
            Assert.Equal(65_536 / 17.0, steady.FloorBytesPerMinute, 9);
            Assert.Equal(65_536 / 85_000.0, steady.FloorBytesPerManifestRow, 9);
            Assert.Equal(65_536 / 17.0 * 129_600, steady.FloorOverTimeBytes, 3);
            Assert.Equal(65_536 / 85_000.0 * 4_050_000, steady.FloorOverTrafficBytes, 3);

            var churned = Verdicts(SeriesFrom(36, 5_000, Alternation()), Resolution).Single();
            Assert.Equal(churned.ThresholdBytes / 17, churned.FloorBytesPerMinute, 9);
            Assert.Equal(23_864.649860, churned.FloorBytesPerMinute, 6);
        }

        [Fact]
        public void TheDetectionLimit_IsTheResolutionOverTheRowsAndMinutesBetweenTheThirds()
        {
            var limit = Limit(Series(1_000, Steady(21, 81_920, 0)), Resolution);

            Assert.Equal(14, limit.MinutesBetweenThirds);
            Assert.Equal(14_000, limit.ManifestRowsBetweenThirds);
            Assert.Equal(65_536 / 14_000.0, limit.BytesPerManifestRow, 9);
            Assert.Equal(65_536 / 14.0 * 129_600, limit.OverTimeBytes, 3);
        }

        [Fact]
        public void TheDetectionLimit_OnSqlServer_OverAnHoursWindow()
        {
            // The 25 samples of minutes 36 to 60 at 346 manifest rows a minute: the thirds' levels are minutes 39.5 and
            // 56.5, 17 minutes and 5,882 rows apart.
            var limit = Limit(SeriesFrom(36, 346, Steady(25, 81_920, 0)), ResolutionBytes("SQLServer"));

            Assert.Equal(17, limit.MinutesBetweenThirds);
            Assert.Equal(5_882, limit.ManifestRowsBetweenThirds);
            Assert.Equal(12.534512070724244, limit.BytesPerManifestRow, 9);
            Assert.Equal(4_336.941176470588, limit.BytesPerMinute, 9);
            Assert.Equal(50_764_773.886433184, limit.OverTrafficBytes, 3);
            Assert.Equal(562_067_576.4705882, limit.OverTimeBytes, 3);
        }

        [Fact]
        public void TheFreeSpace_IsWhatARelationAllocatesLessWhatItUses()
        {
            var sample = new WindowSample(36, 0,
            [
                new RelationSize("BatchManifest.IX", "index", 409_600),
                new RelationSize("BatchManifest.IX", "index used", 16_388),
                new RelationSize("WriterStatus", "table", 270_336),
                new RelationSize("WriterStatus", "table used", 4_312),
                new RelationSize("ExportRun", "table", 49_152),
            ]);

            Assert.Equal(new List<RelationSize>
            {
                new("BatchManifest.IX", "index", 393_212),
                new("WriterStatus", "table", 266_024),
            }, FreeSpace(sample));
        }

        [Fact]
        public void TheMedian_IsTheTextbooks()
        {
            Assert.Equal(2.5, Median([4, 1, 3, 2]));
            Assert.Equal(3, Median([5, 1, 3]));
            Assert.Equal(0, Median([]));
        }
    }
}
