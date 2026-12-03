#nullable enable
using Dapper.Contrib.Extensions;
using System;

namespace MyGeotabAPIAdapter.Database.Models
{
    /// <summary>
    /// A class with properties that map to the columns of the gcap.MiddlewareVersionInfo database table: the version
    /// history of the Cloud Analytics Publisher's schema, gcap.
    /// </summary>
    [Table(GcapDatabaseObjectNames.SchemaName + "." + GcapDatabaseObjectNames.MiddlewareVersionInfoTableName)]
    public class DbGcapMiddlewareVersionInfo : IDbEntity
    {
        /// <inheritdoc/>
        [Write(false)]
        public string DatabaseTableName => GcapDatabaseObjectNames.SchemaName + "." + GcapDatabaseObjectNames.MiddlewareVersionInfoTableName;

        /// <inheritdoc/>
        [Write(false)]
        public Common.DatabaseWriteOperationType DatabaseWriteOperationType { get; set; }

        [Key]
#pragma warning disable IDE1006 // Naming Styles
        public long id { get; set; }
#pragma warning restore IDE1006 // Naming Styles

        /// <summary>
        /// The gcap version that a cumulative or upgrade script installed.
        /// </summary>
        public string DatabaseVersion { get; set; } = string.Empty;

        [ChangeTracker]
        public DateTime RecordCreationTimeUtc { get; set; }
    }
}
