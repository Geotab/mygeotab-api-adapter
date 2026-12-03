using Dapper.Contrib.Extensions;

namespace MyGeotabAPIAdapter.Database.Models
{
    /// <summary>
    /// A row of the PostgreSQL gda.vwStatsForLevel2DigMaintenance view: a gda index, with its size and bloat ratio. The bloat ratio is a RATIO (0..1) - see <see cref="DigMaintenanceThresholds"/>. The view measures it with pgstattuple only where the catalog cannot rule the index out (<see cref="IndexBloatRatioMeasured"/>); elsewhere it is the catalog estimate, designed to err high. Reading the view requires the pgstattuple extension, and EXECUTE on it.
    /// </summary>
    [Table("gda.vwStatsForLevel2DigMaintenance")]
    public class DbGdavwStatForLevel2DigMaintenance_PG : IDbEntity
    {
        /// <inheritdoc/>
        [Write(false)]
        public string DatabaseTableName => "gda.vwStatsForLevel2DigMaintenance";

        /// <inheritdoc/>
        [Write(false)]
        public Common.DatabaseWriteOperationType DatabaseWriteOperationType { get; set; }

        [ExplicitKey]
        public long RowId { get; set; }
        public string SchemaName { get; set; } = string.Empty;
        public string TableName { get; set; } = string.Empty;
        public string IndexName { get; set; } = string.Empty;
        public string IndexSizeText { get; set; } = string.Empty;

        /// <summary>
        /// The size of the index, in bytes.
        /// </summary>
        public long IndexSize { get; set; }

        /// <summary>
        /// The index's free space as a RATIO (0..1) of its size: measured by pgstattuple where <see cref="IndexBloatRatioMeasured"/> is true, and otherwise the view's estimate from the catalog, designed to err high.
        /// </summary>
        public double IndexBloatRatio { get; set; }

        /// <summary>
        /// True where pgstattuple measured <see cref="IndexBloatRatio"/>; false where it is the catalog estimate, which no rebuild rests on. It starts true: a view without this column, from before version 5.3.0.0, measured every row, so true reproduces it; a view with the column sets it on every row.
        /// </summary>
        public bool IndexBloatRatioMeasured { get; set; } = true;
    }
}
