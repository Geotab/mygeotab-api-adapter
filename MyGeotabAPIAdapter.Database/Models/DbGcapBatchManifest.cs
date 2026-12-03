#nullable enable
using Dapper.Contrib.Extensions;
using System;

namespace MyGeotabAPIAdapter.Database.Models
{
    /// <summary>
    /// A class with properties that map to the columns of the gcap.BatchManifest database table: one row per batch that a
    /// service of the adapter commits, per stream, which tells the Cloud Analytics Publisher where to read the batch's rows.
    /// </summary>
    [Table(GcapDatabaseObjectNames.SchemaName + "." + GcapDatabaseObjectNames.BatchManifestTableName)]
    public class DbGcapBatchManifest : IDbEntity
    {
        /// <inheritdoc/>
        [Write(false)]
        public string DatabaseTableName => GcapDatabaseObjectNames.SchemaName + "." + GcapDatabaseObjectNames.BatchManifestTableName;

        /// <inheritdoc/>
        [Write(false)]
        public Common.DatabaseWriteOperationType DatabaseWriteOperationType { get; set; }

        [Key]
#pragma warning disable IDE1006 // Naming Styles
        public long id { get; set; }
#pragma warning restore IDE1006 // Naming Styles

        /// <summary>
        /// The adapter table the batch's rows were written to.
        /// </summary>
        public string TableName { get; set; } = string.Empty;

        /// <summary>
        /// The name of the adapter service that wrote the batch.
        /// </summary>
        public string ServiceId { get; set; } = string.Empty;

        /// <summary>
        /// 1 for a batch, 2 for a location service's intent to update rows.
        /// </summary>
        public short EntryKind { get; set; }

        /// <summary>
        /// The feed version the batch came from, where the service reads a feed.
        /// </summary>
        public long? FeedVersion { get; set; }

        /// <summary>
        /// The number of rows the batch wrote.
        /// </summary>
        public int RecordCount { get; set; }

        /// <summary>
        /// The lowest tracking stamp among the batch's rows, floored to the microsecond.
        /// </summary>
        public DateTime StampMin { get; set; }

        /// <summary>
        /// The highest tracking stamp among the batch's rows, ceilinged to the microsecond.
        /// </summary>
        public DateTime StampMax { get; set; }

        /// <summary>
        /// For a reference table's refresh, the database's clock before the merge, less one second.
        /// </summary>
        public DateTime? BracketMin { get; set; }

        /// <summary>
        /// For a reference table's refresh, the database's clock after the merge, plus one second.
        /// </summary>
        public DateTime? BracketMax { get; set; }

        /// <summary>
        /// The lowest partition key among the batch's rows, floored to the key column's precision.
        /// </summary>
        public DateTime? KeyMin { get; set; }

        /// <summary>
        /// The highest partition key among the batch's rows, ceilinged to the key column's precision.
        /// </summary>
        public DateTime? KeyMax { get; set; }

        /// <summary>
        /// The kind of <see cref="Locator"/>: see <see cref="GcapLocatorKind"/>.
        /// </summary>
        public short LocatorKind { get; set; }

        /// <summary>
        /// Where the batch's rows lie within the key range, encoded by <see cref="GcapLocatorCodec"/>; null for the kinds
        /// that need no bytes.
        /// </summary>
        public byte[]? Locator { get; set; }

        [ChangeTracker]
        public DateTime RecordCreationTimeUtc { get; set; }
    }
}
