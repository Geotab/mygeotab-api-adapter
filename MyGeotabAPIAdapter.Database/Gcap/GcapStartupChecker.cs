#nullable enable
using Dapper;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Logging;
using NLog;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Database
{
    /// <summary>
    /// Interface for a class that checks, at the start of an adapter with the batch manifest switched on, that the adapter
    /// can make every gcap write it will need.
    /// </summary>
    public interface IGcapStartupChecker
    {
        /// <summary>
        /// Checks that each gcap table and view the adapter uses exists with the columns it writes or reads, and that the
        /// adapter's login holds every right its gcap writes need: a probe makes each kind of write in one transaction
        /// that is then rolled back. Throws, naming the object, column or right, if a check fails. Run it after
        /// <see cref="IGcapDatabaseValidator.ValidateDatabaseVersion"/>.
        /// </summary>
        void CheckObjectsAndRights();
    }

    /// <summary>
    /// The <see cref="IGcapStartupChecker"/>.
    /// </summary>
    public class GcapStartupChecker : IGcapStartupChecker
    {
        /// <summary>
        /// The ServiceId of the probe's rows, which the probe's rollback removes.
        /// </summary>
        internal const string ProbeServiceId = "StartupProbe";

        const string ProbeTableName = "Devices2";

        /// <summary>
        /// The gcap objects the adapter uses, with the columns it writes or reads; null for the view, which it reads
        /// without naming columns.
        /// </summary>
        internal static readonly IReadOnlyDictionary<string, string[]?> RequiredColumns = new Dictionary<string, string[]?>
        {
            [GcapDatabaseObjectNames.BatchManifestTableName] = new[] { "id", "TableName", "ServiceId", "EntryKind", "FeedVersion", "RecordCount", "StampMin", "StampMax", "BracketMin", "BracketMax", "KeyMin", "KeyMax", "LocatorKind", "Locator", "RecordCreationTimeUtc" },
            [GcapDatabaseObjectNames.PurgeSummaryTableName] = new[] { "TableName", "ServiceId", "FirstManifestId", "LastManifestId", "BatchCount", "RecordCountTotal", "StampMin", "StampMax", "KeyMin", "KeyMax", "KeyRanges" },
            [GcapDatabaseObjectNames.WriterStatusTableName] = new[] { "ServiceId", "MachineName", "AdapterVersion", "Enabled", "StartedUtc", "HeartbeatUtc", "StoppedUtc", "LastTrackingUtc", "RecordLastChangedUtc" },
            [GcapDatabaseObjectNames.WriterGapTableName] = new[] { "ServiceId", "TableName", "MachineName", "AnnouncedUtc", "UnannouncedUtc" },
            [GcapDatabaseObjectNames.MaintenanceRequestTableName] = new[] { "id", "RequestId", "Operation", "State", "MachineName", "RequestedUtc", "RefreshedUtc" },
            [GcapDatabaseObjectNames.PublisherLeaseTableName] = new[] { "id", "MachineName", "HeartbeatUtc", "AckRequestId", "AckRefreshedUtc", "AckOverdueUtc" },
            [GcapDatabaseObjectNames.RetirementHoldViewName] = null,
        };

        readonly IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context;
        readonly IExceptionHelper exceptionHelper;
        readonly IGcapManifestWriter manifestWriter;
        readonly Logger logger = LogManager.GetCurrentClassLogger();

        /// <summary>
        /// Initializes a new instance of the <see cref="GcapStartupChecker"/> class.
        /// </summary>
        public GcapStartupChecker(IExceptionHelper exceptionHelper, IGcapManifestWriter manifestWriter, IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context)
        {
            this.exceptionHelper = exceptionHelper;
            this.manifestWriter = manifestWriter;
            this.context = context;
        }

        /// <inheritdoc/>
        public void CheckObjectsAndRights()
        {
            try
            {
                // The adapter calls this from its start-up check, as the host starts, before any hosted service is created,
                // where there is no synchronization context to deadlock on.
#pragma warning disable VSTHRD002 // Avoid problematic synchronous waits
                CheckObjectsAndRightsAsync(CancellationToken.None).GetAwaiter().GetResult();
#pragma warning restore VSTHRD002 // Avoid problematic synchronous waits
                logger.Info($"The '{GcapDatabaseObjectNames.SchemaName}' objects that the batch manifest uses are present, and this login holds the rights its writes need.");
            }
            catch (Exception ex)
            {
                exceptionHelper.LogException(ex, NLogLogLevelName.Error, $"An exception was encountered while checking the adapter's access to the Cloud Analytics Publisher schema '{GcapDatabaseObjectNames.SchemaName}'.");
                throw;
            }
        }

        /// <summary>
        /// The checks, on a standalone connection.
        /// </summary>
        internal async Task CheckObjectsAndRightsAsync(CancellationToken cancellationToken)
        {
            await using var connection = await GcapConnections.OpenStandaloneAsync(context);

            var presentColumns = await connection.QueryAsync<(string TableName, string ColumnName)>(new CommandDefinition(
                "SELECT TABLE_NAME, COLUMN_NAME FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = 'gcap';", cancellationToken: cancellationToken));
            var missing = FindMissingColumns(presentColumns);
            if (missing.Count != 0)
            {
                throw new Exception($"The '{GcapDatabaseObjectNames.SchemaName}' schema lacks objects or columns that the batch manifest uses, or this login can't see them: {string.Join(", ", missing)}. Install or upgrade gcap with the Cloud Analytics Publisher's scripts, or switch off AppSettings:CloudAnalyticsPublisher:EnableBatchManifest.");
            }

            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await ProbeAsync(connection, transaction, cancellationToken);
            await transaction.RollbackAsync(cancellationToken);
        }

        /// <summary>
        /// Returns each required object or column that <paramref name="presentColumns"/> lacks, as "gcap.Object" or
        /// "gcap.Object.Column".
        /// </summary>
        internal static IReadOnlyList<string> FindMissingColumns(IEnumerable<(string TableName, string ColumnName)> presentColumns)
        {
            var present = presentColumns.ToLookup(column => column.TableName, column => column.ColumnName, StringComparer.Ordinal);
            var missing = new List<string>();
            foreach (var (objectName, columns) in RequiredColumns)
            {
                var objectColumns = present[objectName].ToHashSet(StringComparer.Ordinal);
                if (objectColumns.Count == 0)
                {
                    missing.Add($"{GcapDatabaseObjectNames.SchemaName}.{objectName}");
                    continue;
                }
                missing.AddRange((columns ?? Array.Empty<string>()).Where(column => !objectColumns.Contains(column)).Select(column => $"{GcapDatabaseObjectNames.SchemaName}.{objectName}.{column}"));
            }
            return missing;
        }

        /// <summary>
        /// Makes each kind of write the adapter's gcap code makes, and each read, in <paramref name="transaction"/>, which
        /// the caller rolls back.
        /// </summary>
        async Task ProbeAsync(DbConnection connection, DbTransaction transaction, CancellationToken cancellationToken)
        {
            var providerType = context.ProviderType;
            string Table(string name) => GcapDatabaseObjectNames.Qualify(name, providerType);
            string Column(string name) => providerType == DataAccessProviderType.PostgreSQL ? $"\"{name}\"" : $"[{name}]";
            string Columns(params string[] names) => string.Join(", ", names.Select(Column));
            var now = providerType == DataAccessProviderType.PostgreSQL ? "(clock_timestamp() AT TIME ZONE 'UTC')" : "SYSUTCDATETIME()";
            var falseValue = providerType == DataAccessProviderType.PostgreSQL ? "false" : "0";
            var machine = new { MachineName = Environment.MachineName };

            async Task StepAsync(string action, string right, string objectName, Func<Task> statement)
            {
                try
                {
                    await statement();
                }
                catch (Exception ex)
                {
                    throw new Exception($"The batch manifest's start-up probe could not {action} '{GcapDatabaseObjectNames.SchemaName}.{objectName}': the adapter's login needs {right} on it, as the Cloud Analytics Publisher's cumulative script grants. Grant it, or switch off AppSettings:CloudAnalyticsPublisher:EnableBatchManifest.", ex);
                }
            }

            Task<int> ExecuteAsync(string sql, object? parameters = null) => connection.ExecuteAsync(new CommandDefinition(sql, parameters, transaction, cancellationToken: cancellationToken));

            var probeEntry = GcapManifestEntry.ForReference(GcapStreamCatalog.GetByTableName(ProbeTableName), 0, DateTime.UtcNow, DateTime.UtcNow, null);
            await StepAsync("insert into", "INSERT", GcapDatabaseObjectNames.BatchManifestTableName, () => manifestWriter.InsertBatchEntryAsync(connection, transaction, providerType, probeEntry, context.TimeoutSecondsForDatabaseTasks, cancellationToken));

            await StepAsync("insert into", "INSERT", GcapDatabaseObjectNames.PurgeSummaryTableName, () => ExecuteAsync(
                $"INSERT INTO {Table(GcapDatabaseObjectNames.PurgeSummaryTableName)} ({Columns("TableName", "ServiceId", "FirstManifestId", "LastManifestId", "BatchCount", "RecordCountTotal", "StampMin", "StampMax")}) " +
                $"VALUES ('{ProbeTableName}', '{ProbeServiceId}', 0, 0, 0, 0, {now}, {now});"));

            await StepAsync("insert into", "INSERT", GcapDatabaseObjectNames.WriterGapTableName, () => ExecuteAsync(
                $"INSERT INTO {Table(GcapDatabaseObjectNames.WriterGapTableName)} ({Columns("ServiceId", "TableName", "MachineName", "UnannouncedUtc")}) " +
                $"VALUES ('{ProbeServiceId}', '{ProbeTableName}', @MachineName, {now});", machine));

            await StepAsync("insert into", "INSERT", GcapDatabaseObjectNames.WriterStatusTableName, () => ExecuteAsync(
                $"INSERT INTO {Table(GcapDatabaseObjectNames.WriterStatusTableName)} ({Columns("ServiceId", "MachineName", "AdapterVersion", "Enabled", "StartedUtc", "HeartbeatUtc", "RecordLastChangedUtc")}) " +
                $"VALUES ('{ProbeServiceId}', @MachineName, '0.0.0.0', {falseValue}, {now}, {now}, {now});", machine));

            await StepAsync("update", "UPDATE", GcapDatabaseObjectNames.WriterStatusTableName, () => ExecuteAsync(
                $"UPDATE {Table(GcapDatabaseObjectNames.WriterStatusTableName)} SET {Column("HeartbeatUtc")} = {now} WHERE {Column("ServiceId")} = '{ProbeServiceId}' AND {Column("MachineName")} = @MachineName;", machine));

            await StepAsync("update", "UPDATE", GcapDatabaseObjectNames.MaintenanceRequestTableName, () => ExecuteAsync(
                $"UPDATE {Table(GcapDatabaseObjectNames.MaintenanceRequestTableName)} SET {Column("RefreshedUtc")} = {Column("RefreshedUtc")} WHERE {Column("id")} = 1;"));

            await StepAsync("read", "SELECT", GcapDatabaseObjectNames.PublisherLeaseTableName, () => ExecuteAsync(
                $"SELECT COUNT(*) FROM {Table(GcapDatabaseObjectNames.PublisherLeaseTableName)};"));

            await StepAsync("read", "SELECT", GcapDatabaseObjectNames.RetirementHoldViewName, () => ExecuteAsync(
                $"SELECT COUNT(*) FROM {Table(GcapDatabaseObjectNames.RetirementHoldViewName)};"));

            await StepAsync("delete from", "DELETE", GcapDatabaseObjectNames.BatchManifestTableName, () => ExecuteAsync(
                $"DELETE FROM {Table(GcapDatabaseObjectNames.BatchManifestTableName)} WHERE {Column("id")} = (SELECT MAX({Column("id")}) FROM {Table(GcapDatabaseObjectNames.BatchManifestTableName)});"));
        }
    }
}
