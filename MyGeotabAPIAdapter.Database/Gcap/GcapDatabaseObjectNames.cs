using System;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Database
{
    /// <summary>
    /// The names of the objects in the Cloud Analytics Publisher's schema, gcap, which lives in the adapter database. The
    /// adapter and the publisher share this one list. The names are constants so that model attributes can use them, and
    /// <see cref="Qualify(string, DataAccessProviderType)"/> quotes one for explicit SQL.
    /// </summary>
    public static class GcapDatabaseObjectNames
    {
        /// <summary>
        /// The schema that holds every gcap object.
        /// </summary>
        public const string SchemaName = "gcap";

        /// <summary>
        /// gcap's version history.
        /// </summary>
        public const string MiddlewareVersionInfoTableName = "MiddlewareVersionInfo";

        /// <summary>
        /// The one row that identifies the database as a source, and the state the adapter's clear script resets.
        /// </summary>
        public const string PublisherInstanceTableName = "PublisherInstance";

        /// <summary>
        /// One row per batch that a service of the adapter commits, per stream.
        /// </summary>
        public const string BatchManifestTableName = "BatchManifest";

        /// <summary>
        /// What the adapter's safety net purged from the manifest before the publisher read it.
        /// </summary>
        public const string PurgeSummaryTableName = "PurgeSummary";

        /// <summary>
        /// One row per writer service per copy of the adapter that has publishing switched on.
        /// </summary>
        public const string WriterStatusTableName = "WriterStatus";

        /// <summary>
        /// The one row through which the adapter asks the publisher to pause for database maintenance.
        /// </summary>
        public const string MaintenanceRequestTableName = "MaintenanceRequest";

        /// <summary>
        /// The one row holding the running publisher's lease, heartbeat and acknowledgement.
        /// </summary>
        public const string PublisherLeaseTableName = "PublisherLease";

        /// <summary>
        /// Each stream's cursor.
        /// </summary>
        public const string StreamProgressTableName = "StreamProgress";

        /// <summary>
        /// Which tables the publisher publishes.
        /// </summary>
        public const string PublishedTableTableName = "PublishedTable";

        /// <summary>
        /// Exports, snapshots and repairs.
        /// </summary>
        public const string ExportRunTableName = "ExportRun";

        /// <summary>
        /// A publishing cycle whose files are being written.
        /// </summary>
        public const string PendingCycleTableName = "PendingCycle";

        /// <summary>
        /// The files of the pending cycle.
        /// </summary>
        public const string PendingFileTableName = "PendingFile";

        /// <summary>
        /// Tracking stamps that moved while no copy of the adapter with publishing switched on announced them.
        /// </summary>
        public const string WriterGapTableName = "WriterGap";

        /// <summary>
        /// The view the adapter's partition retirement utilities read.
        /// </summary>
        public const string RetirementHoldViewName = "RetirementHold";

        /// <summary>
        /// The reset routine the adapter's clear script calls, on PostgreSQL (a function).
        /// </summary>
        public const string ResetForAdapterClearFunctionName = "fnResetForAdapterClear";

        /// <summary>
        /// The reset routine the adapter's clear script calls, on SQL Server (a procedure).
        /// </summary>
        public const string ResetForAdapterClearProcedureName = "spResetForAdapterClear";

        /// <summary>
        /// Returns <paramref name="objectName"/> qualified with the gcap schema and quoted for the provider:
        /// <c>gcap."BatchManifest"</c> on PostgreSQL, <c>[gcap].[BatchManifest]</c> on SQL Server.
        /// </summary>
        /// <param name="objectName">One of this class's object names.</param>
        /// <param name="providerType">The database provider the SQL is for.</param>
        public static string Qualify(string objectName, DataAccessProviderType providerType)
        {
            return providerType switch
            {
                DataAccessProviderType.PostgreSQL => $"{SchemaName}.\"{objectName}\"",
                DataAccessProviderType.SQLServer => $"[{SchemaName}].[{objectName}]",
                _ => throw new NotSupportedException($"The '{providerType}' DataAccessProviderType is not supported.")
            };
        }
    }
}
