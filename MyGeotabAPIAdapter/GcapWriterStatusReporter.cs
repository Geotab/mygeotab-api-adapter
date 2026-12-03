#nullable enable
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Logging;
using NLog;
using Polly;
using Polly.Wrap;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MyGeotabAPIAdapter
{
    /// <summary>
    /// The <see cref="IGcapWriterStatusReporter"/>. It identifies this copy by the machine name it also writes to
    /// OServiceTracking2.AdapterMachineName.
    /// </summary>
    public class GcapWriterStatusReporter : IGcapWriterStatusReporter
    {
        string CurrentClassName { get => $"{GetType().Assembly.GetName().Name}.{GetType().Name} (v{GetType().Assembly.GetName().Version})"; }
        string DefaultErrorMessagePrefix { get => $"{CurrentClassName} process caught an exception"; }

        readonly AsyncPolicyWrap asyncRetryPolicyForDatabaseTransactions;
        readonly IAdapterConfiguration adapterConfiguration;
        readonly IAdapterEnvironment<DbOServiceTracking2> adapterEnvironment;
        readonly IExceptionHelper exceptionHelper;
        readonly IGcapWriterStatusStore gcapWriterStatusStore;
        readonly Logger logger = LogManager.GetCurrentClassLogger();
        readonly ConcurrentDictionary<string, bool> registeredServiceIds = new(StringComparer.Ordinal);
        readonly ConcurrentDictionary<string, bool> serviceIdsWarnedOfAMissingRow = new(StringComparer.Ordinal);

        /// <summary>
        /// Initializes a new instance of the <see cref="GcapWriterStatusReporter"/> class.
        /// </summary>
        public GcapWriterStatusReporter(IAdapterConfiguration adapterConfiguration, IAdapterEnvironment<DbOServiceTracking2> adapterEnvironment, IExceptionHelper exceptionHelper, IGcapWriterStatusStore gcapWriterStatusStore)
        {
            this.adapterConfiguration = adapterConfiguration;
            this.adapterEnvironment = adapterEnvironment;
            this.exceptionHelper = exceptionHelper;
            this.gcapWriterStatusStore = gcapWriterStatusStore;

            // Setup a database transaction retry policy.
            asyncRetryPolicyForDatabaseTransactions = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(logger);
        }

        /// <inheritdoc/>
        public IReadOnlyCollection<string> RegisteredServiceIds { get => registeredServiceIds.Keys.OrderBy(serviceId => serviceId, StringComparer.Ordinal).ToArray(); }

        /// <inheritdoc/>
        public bool AnnouncesTrackingWritesOf(string serviceId)
        {
            return adapterConfiguration.EnableBatchManifest == true && registeredServiceIds.ContainsKey(serviceId);
        }

        /// <inheritdoc/>
        public async Task AnnounceTrackingWriteAsync(IDatabaseUnitOfWorkContext context, string serviceId, long trackingId)
        {
            var updatedRowCount = await gcapWriterStatusStore.AnnounceTrackingWriteAsync(context, serviceId, adapterEnvironment.AdapterMachineName, trackingId);
            if (updatedRowCount == 0 && serviceIdsWarnedOfAMissingRow.TryAdd(serviceId, true))
            {
                logger.Warn($"{CurrentClassName}: {serviceId} has no writer status row for machine '{adapterEnvironment.AdapterMachineName}' in the Cloud Analytics Publisher's schema '{GcapDatabaseObjectNames.SchemaName}', so its tracking writes go unannounced and the publisher will repair them as a writer gap. Restart the adapter to record the row again.");
            }
        }

        /// <inheritdoc/>
        public async Task MarkStoppedAsync()
        {
            var serviceIds = RegisteredServiceIds;
            if (serviceIds.Count == 0)
            {
                return;
            }
            try
            {
                var markedRowCount = await gcapWriterStatusStore.MarkStoppedAsync(adapterEnvironment.AdapterMachineName, serviceIds);
                logger.Info($"{CurrentClassName}: marked {markedRowCount} writer status row(s) of machine '{adapterEnvironment.AdapterMachineName}' stopped.");
            }
            catch (Exception ex)
            {
                logger.Warn($"{CurrentClassName}: could not mark the writer status rows of machine '{adapterEnvironment.AdapterMachineName}' stopped; the Cloud Analytics Publisher will see their heartbeat go stale instead. {ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <inheritdoc/>
        public async Task RecordServiceStartAsync(AdapterService adapterService, bool serviceEnabled)
        {
            var serviceId = adapterService.ToString();
            var tableNames = GcapStreamCatalog.GetByServiceId(serviceId).Select(stream => stream.TableName).ToArray();
            var writerGapCount = 0;

            await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async pollyContext =>
            {
                try
                {
                    writerGapCount = await gcapWriterStatusStore.RecordStartAsync(serviceId, adapterEnvironment.AdapterMachineName, adapterEnvironment.AdapterVersion.ToString(), serviceEnabled, tableNames);
                }
                catch (Exception ex)
                {
                    exceptionHelper.LogException(ex, NLogLogLevelName.Error, $"{DefaultErrorMessagePrefix} while recording the start of {serviceId} in the Cloud Analytics Publisher's writer status");
                    throw;
                }
            }, new Context());

            registeredServiceIds[serviceId] = true;
            if (writerGapCount != 0)
            {
                logger.Warn($"{CurrentClassName}: {serviceId}'s tracking record was written since the last write that a copy of the adapter with the batch manifest switched on announced: some copy wrote it with the switch off, or ran an older version. Recorded {writerGapCount} writer gap(s), for {string.Join(", ", tableNames)}; the Cloud Analytics Publisher repairs them.");
            }
        }

        /// <inheritdoc/>
        public async Task RefreshHeartbeatsAsync(CancellationToken cancellationToken)
        {
            var serviceIds = RegisteredServiceIds;
            if (serviceIds.Count == 0)
            {
                return;
            }
            try
            {
                await gcapWriterStatusStore.RefreshHeartbeatsAsync(adapterEnvironment.AdapterMachineName, serviceIds, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.Warn($"{CurrentClassName}: could not refresh the heartbeat of the writer status rows of machine '{adapterEnvironment.AdapterMachineName}'; the next refresh tries again. {ex.GetType().Name}: {ex.Message}");
            }
        }
    }
}
