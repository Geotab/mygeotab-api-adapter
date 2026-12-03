using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Services;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Which rows of the PostgreSQL Level 2 maintenance view are rebuilt. The view measures an index with pgstattuple only
    /// where its catalog estimate, an upper bound, cannot rule it out; every other row carries that upper bound. So a
    /// rebuild must rest on a measured ratio: an estimated ratio, however high, never triggers one.
    /// </summary>
    public class PostgreSqlLevel2IndexSelectionTests
    {
        const double Threshold = 0.3;
        const long SizeThresholdBytes = 1000;

        static DbvwStatForLevel2DBMaintenance_PG Row(bool measured, double ratio, long sizeBytes) =>
            new() { SchemaName = "public", TableName = "T", IndexName = "IX_T", IndexBloatRatioMeasured = measured, IndexBloatRatio = ratio, IndexSize = sizeBytes };

        [Fact]
        public void AMeasuredRatioOverTheThreshold_OnAnIndexOverTheSizeThreshold_IsRebuilt()
        {
            Assert.True(PostgreSqlLevel2IndexSelection.ShouldReindex(Row(true, 0.31, 16384), Threshold, SizeThresholdBytes));
        }

        [Theory]
        [InlineData(0.31)]
        [InlineData(0.9)]
        public void AnEstimatedRatio_IsNeverRebuilt_HoweverHigh(double ratio)
        {
            Assert.False(PostgreSqlLevel2IndexSelection.ShouldReindex(Row(false, ratio, 1 << 30), Threshold, SizeThresholdBytes));
        }

        [Theory]
        [InlineData(0.3)]
        [InlineData(0.29)]
        [InlineData(0.0)]
        public void AMeasuredRatioAtOrBelowTheThreshold_IsNotRebuilt(double ratio)
        {
            Assert.False(PostgreSqlLevel2IndexSelection.ShouldReindex(Row(true, ratio, 16384), Threshold, SizeThresholdBytes));
        }

        [Theory]
        [InlineData(1000)]
        [InlineData(0)]
        public void AnIndexAtOrBelowTheSizeThreshold_IsNotRebuilt(long sizeBytes)
        {
            Assert.False(PostgreSqlLevel2IndexSelection.ShouldReindex(Row(true, 0.9, sizeBytes), Threshold, SizeThresholdBytes));
        }

        [Fact]
        public void TheServiceThresholds_AreTheOnesTheseTestsAssume()
        {
            // The view's measuring cutoff is tied to the bloat threshold by Level2MaintenanceViewScriptTests; these are the
            // values the service passes.
            Assert.Equal(Threshold, DatabaseMaintenanceService2.PG_ReindexThreshold_BloatRatio);
            Assert.Equal(SizeThresholdBytes, DatabaseMaintenanceService2.PG_ReindexThreshold_IndexSizeBytes);
        }
    }
}
