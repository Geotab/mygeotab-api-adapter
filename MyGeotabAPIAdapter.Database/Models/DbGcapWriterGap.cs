#nullable enable
using Dapper.Contrib.Extensions;
using System;

namespace MyGeotabAPIAdapter.Database.Models
{
    /// <summary>
    /// A class with properties that map to the columns of the gcap.WriterGap database table: a tracking stamp that moved
    /// while no copy of the adapter with publishing switched on announced it, one row per table the service writes.
    /// </summary>
    [Table(GcapDatabaseObjectNames.SchemaName + "." + GcapDatabaseObjectNames.WriterGapTableName)]
    public class DbGcapWriterGap : IDbEntity
    {
        /// <inheritdoc/>
        [Write(false)]
        public string DatabaseTableName => GcapDatabaseObjectNames.SchemaName + "." + GcapDatabaseObjectNames.WriterGapTableName;

        /// <inheritdoc/>
        [Write(false)]
        public Common.DatabaseWriteOperationType DatabaseWriteOperationType { get; set; }

        [Key]
#pragma warning disable IDE1006 // Naming Styles
        public long id { get; set; }
#pragma warning restore IDE1006 // Naming Styles

        /// <summary>
        /// The name of the adapter service whose tracking row moved.
        /// </summary>
        public string ServiceId { get; set; } = string.Empty;

        /// <summary>
        /// A table the service writes.
        /// </summary>
        public string TableName { get; set; } = string.Empty;

        /// <summary>
        /// The machine named in the tracking row.
        /// </summary>
        public string MachineName { get; set; } = string.Empty;

        /// <summary>
        /// The last stamp a copy with publishing switched on announced, if any.
        /// </summary>
        public DateTime? AnnouncedUtc { get; set; }

        /// <summary>
        /// The tracking row's stamp found at the start.
        /// </summary>
        public DateTime UnannouncedUtc { get; set; }

        [ChangeTracker]
        public DateTime RecordCreationTimeUtc { get; set; }
    }
}
