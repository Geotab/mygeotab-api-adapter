using Dapper.Contrib.Extensions;

namespace MyGeotabAPIAdapter.Database.Models
{
    [Table("vwStatsForLevel2DBMaintenance")]
    public class DbvwStatForLevel2DBMaintenance_PG : IDbEntity
    {
        /// <inheritdoc/>
        [Write(false)]
        public string DatabaseTableName => "vwStatsForLevel2DBMaintenance";

        /// <inheritdoc/>
        [Write(false)]
        public Common.DatabaseWriteOperationType DatabaseWriteOperationType { get; set; }

        [ExplicitKey]
        public long RowId { get; set; }
        public string SchemaName { get; set; }
        public string TableName { get; set; }
        public string IndexName { get; set; }
        public string IndexSizeText { get; set; }
        public long IndexSize { get; set; }
        public double IndexBloatRatio { get; set; }

        /// <summary>
        /// Whether <see cref="IndexBloatRatio"/> was measured with pgstattuple. When <c>false</c>, the view didn't measure the index - its estimate from the catalog ruled it out or, for an index on a very large table whose distinct count can't be trusted, its day of the week hasn't come round since the last successful Level 2 run - and <see cref="IndexBloatRatio"/> holds that estimate, designed to be an upper bound on the ratio, rather than a measurement.
        /// </summary>
        public bool IndexBloatRatioMeasured { get; set; }
    }
}
