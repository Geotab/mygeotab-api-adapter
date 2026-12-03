#nullable enable
using Dapper.Contrib.Extensions;
using System;

namespace MyGeotabAPIAdapter.Database.Models
{
    /// <summary>
    /// A class with properties that map to the columns of the gcap.PurgeSummary database table: what the adapter's safety
    /// net purged from gcap.BatchManifest before the Cloud Analytics Publisher read it, so the publisher can repair the gap.
    /// </summary>
    [Table(GcapDatabaseObjectNames.SchemaName + "." + GcapDatabaseObjectNames.PurgeSummaryTableName)]
    public class DbGcapPurgeSummary : IDbEntity
    {
        /// <inheritdoc/>
        [Write(false)]
        public string DatabaseTableName => GcapDatabaseObjectNames.SchemaName + "." + GcapDatabaseObjectNames.PurgeSummaryTableName;

        /// <inheritdoc/>
        [Write(false)]
        public Common.DatabaseWriteOperationType DatabaseWriteOperationType { get; set; }

        [Key]
#pragma warning disable IDE1006 // Naming Styles
        public long id { get; set; }
#pragma warning restore IDE1006 // Naming Styles

        /// <summary>
        /// The adapter table of the purged batches.
        /// </summary>
        public string TableName { get; set; } = string.Empty;

        /// <summary>
        /// The name of the adapter service that wrote the purged batches.
        /// </summary>
        public string ServiceId { get; set; } = string.Empty;

        /// <summary>
        /// The id of the first purged manifest row.
        /// </summary>
        public long FirstManifestId { get; set; }

        /// <summary>
        /// The id of the last purged manifest row.
        /// </summary>
        public long LastManifestId { get; set; }

        /// <summary>
        /// The number of manifest rows purged.
        /// </summary>
        public int BatchCount { get; set; }

        /// <summary>
        /// The total of the purged rows' record counts.
        /// </summary>
        public long RecordCountTotal { get; set; }

        /// <summary>
        /// The lowest tracking stamp among the purged batches, their refresh brackets included.
        /// </summary>
        public DateTime StampMin { get; set; }

        /// <summary>
        /// The highest tracking stamp among the purged batches, their refresh brackets included.
        /// </summary>
        public DateTime StampMax { get; set; }

        /// <summary>
        /// The lowest partition key among the purged batches.
        /// </summary>
        public DateTime? KeyMin { get; set; }

        /// <summary>
        /// The highest partition key among the purged batches.
        /// </summary>
        public DateTime? KeyMax { get; set; }

        /// <summary>
        /// The purged batches' key windows as JSON, merged where they overlap or lie within a day of each other.
        /// </summary>
        public string? KeyRanges { get; set; }

        [ChangeTracker]
        public DateTime RecordCreationTimeUtc { get; set; }
    }
}
