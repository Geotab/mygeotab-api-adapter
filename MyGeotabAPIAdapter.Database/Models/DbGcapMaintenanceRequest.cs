#nullable enable
using Dapper.Contrib.Extensions;
using System;

namespace MyGeotabAPIAdapter.Database.Models
{
    /// <summary>
    /// A class with properties that map to the columns of the gcap.MaintenanceRequest database table: the one row through
    /// which the adapter asks the Cloud Analytics Publisher to pause while it maintains the database.
    /// </summary>
    [Table(GcapDatabaseObjectNames.SchemaName + "." + GcapDatabaseObjectNames.MaintenanceRequestTableName)]
    public class DbGcapMaintenanceRequest : IDbEntity
    {
        /// <inheritdoc/>
        [Write(false)]
        public string DatabaseTableName => GcapDatabaseObjectNames.SchemaName + "." + GcapDatabaseObjectNames.MaintenanceRequestTableName;

        /// <inheritdoc/>
        [Write(false)]
        public Common.DatabaseWriteOperationType DatabaseWriteOperationType { get; set; }

        /// <summary>
        /// Always 1: the table has one row.
        /// </summary>
        [ExplicitKey]
#pragma warning disable IDE1006 // Naming Styles
        public int id { get; set; }
#pragma warning restore IDE1006 // Naming Styles

        /// <summary>
        /// Identifies the current or last request.
        /// </summary>
        public Guid? RequestId { get; set; }

        /// <summary>
        /// The maintenance requested: Level2, Partition or StartupPartition.
        /// </summary>
        public string? Operation { get; set; }

        /// <summary>
        /// 0 idle or released, 1 requested.
        /// </summary>
        public short State { get; set; }

        /// <summary>
        /// The machine of the copy of the adapter that made the request.
        /// </summary>
        public string? MachineName { get; set; }

        /// <summary>
        /// When the request was made, by the database's clock.
        /// </summary>
        public DateTime? RequestedUtc { get; set; }

        /// <summary>
        /// When the requester last refreshed the request, by the database's clock.
        /// </summary>
        public DateTime? RefreshedUtc { get; set; }
    }
}
