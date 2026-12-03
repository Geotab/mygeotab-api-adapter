#nullable enable
using Dapper.Contrib.Extensions;
using System;

namespace MyGeotabAPIAdapter.Database.Models
{
    /// <summary>
    /// A class with properties that map to the columns of the gcap.PublisherLease database table: the one row holding the
    /// running Cloud Analytics Publisher's lease, its heartbeat and its acknowledgement of a maintenance request.
    /// </summary>
    [Table(GcapDatabaseObjectNames.SchemaName + "." + GcapDatabaseObjectNames.PublisherLeaseTableName)]
    public class DbGcapPublisherLease : IDbEntity
    {
        /// <inheritdoc/>
        [Write(false)]
        public string DatabaseTableName => GcapDatabaseObjectNames.SchemaName + "." + GcapDatabaseObjectNames.PublisherLeaseTableName;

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
        /// Identifies the running publisher's lease.
        /// </summary>
        public Guid? LeaseId { get; set; }

        /// <summary>
        /// The machine that runs the publisher.
        /// </summary>
        public string? MachineName { get; set; }

        /// <summary>
        /// The publisher's process id.
        /// </summary>
        public int? ProcessId { get; set; }

        /// <summary>
        /// The publisher's version.
        /// </summary>
        public string? PublisherVersion { get; set; }

        /// <summary>
        /// When the publisher took the lease.
        /// </summary>
        public DateTime? StartedUtc { get; set; }

        /// <summary>
        /// When the publisher last renewed the lease, by the database's clock.
        /// </summary>
        public DateTime? HeartbeatUtc { get; set; }

        /// <summary>
        /// The maintenance request the publisher last acknowledged.
        /// </summary>
        public Guid? AckRequestId { get; set; }

        /// <summary>
        /// The request's refresh time that the acknowledgement answers.
        /// </summary>
        public DateTime? AckRefreshedUtc { get; set; }

        /// <summary>
        /// When the publisher acknowledged the request.
        /// </summary>
        public DateTime? AckUtc { get; set; }

        /// <summary>
        /// Set while an acknowledgement is more than 60 seconds overdue, which tells the adapter to stop waiting.
        /// </summary>
        public DateTime? AckOverdueUtc { get; set; }
    }
}
