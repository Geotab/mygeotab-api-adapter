#nullable enable
using Dapper.Contrib.Extensions;
using System;

namespace MyGeotabAPIAdapter.Database.Models
{
    /// <summary>
    /// A class with properties that map to the columns of the gcap.WriterStatus database table: one row per writer service
    /// per copy of the adapter that has publishing switched on.
    /// </summary>
    [Table(GcapDatabaseObjectNames.SchemaName + "." + GcapDatabaseObjectNames.WriterStatusTableName)]
    public class DbGcapWriterStatus : IDbEntity
    {
        /// <inheritdoc/>
        [Write(false)]
        public string DatabaseTableName => GcapDatabaseObjectNames.SchemaName + "." + GcapDatabaseObjectNames.WriterStatusTableName;

        /// <inheritdoc/>
        [Write(false)]
        public Common.DatabaseWriteOperationType DatabaseWriteOperationType { get; set; }

        /// <summary>
        /// The name of the adapter service.
        /// </summary>
        [ExplicitKey]
        public string ServiceId { get; set; } = string.Empty;

        /// <summary>
        /// The machine that runs the copy of the adapter.
        /// </summary>
        [ExplicitKey]
        public string MachineName { get; set; } = string.Empty;

        /// <summary>
        /// The version of that copy of the adapter.
        /// </summary>
        public string AdapterVersion { get; set; } = string.Empty;

        /// <summary>
        /// Whether the service is enabled in that copy of the adapter.
        /// </summary>
        public bool Enabled { get; set; }

        /// <summary>
        /// When the service started.
        /// </summary>
        public DateTime StartedUtc { get; set; }

        /// <summary>
        /// When the service last renewed its heartbeat.
        /// </summary>
        public DateTime HeartbeatUtc { get; set; }

        /// <summary>
        /// When the service stopped cleanly; cleared at its start.
        /// </summary>
        public DateTime? StoppedUtc { get; set; }

        /// <summary>
        /// The tracking stamp the service last announced: the value it writes to its OServiceTracking2 row.
        /// </summary>
        public DateTime? LastTrackingUtc { get; set; }

        [ChangeTracker]
        public DateTime RecordLastChangedUtc { get; set; }
    }
}
