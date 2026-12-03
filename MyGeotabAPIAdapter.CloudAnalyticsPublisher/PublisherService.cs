using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Coordination;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Startup;
using NLog;
using System.Globalization;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher
{
    /// <summary>
    /// The Cloud Analytics Publisher's hosted service: the working directory's check, start-up steps 2-8 in order (the
    /// settings, step 1, were read before the host was built) and the destination's probe (step 9's first part), then the
    /// cycle loop until the publisher stops. The cycle runs steps 9 to 13 as its preparation, so their passing failures
    /// retry inside the loop. A start-up step that fails refuses the start with exit code 1, as does a refusal in the
    /// preparation, and nothing is written to the database before the lease is taken. On a stop the work is cancelled,
    /// the loop ends, the coordinator stops and the lease is released, so the adapter stops waiting for this publisher at
    /// once; the working directory's lock is released last.
    /// </summary>
    public sealed class PublisherService : BackgroundService
    {
        readonly Logger logger = LogManager.GetCurrentClassLogger();
        readonly PublisherSettings settings;
        readonly IStartupSteps steps;
        readonly IPublishCycleFactory cycleFactory;
        readonly IPublisherStopper stopper;
        readonly TimeProvider timeProvider;

        /// <summary>
        /// Initializes a new instance of the <see cref="PublisherService"/> class.
        /// </summary>
        public PublisherService(PublisherSettings settings, IStartupSteps steps, IPublishCycleFactory cycleFactory, IPublisherStopper stopper, TimeProvider timeProvider)
        {
            this.settings = settings;
            this.steps = steps;
            this.cycleFactory = cycleFactory;
            this.stopper = stopper;
            this.timeProvider = timeProvider;
        }

        /// <inheritdoc/>
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            using var work = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, stopper.StopToken);
            PublisherLease? lease = null;
            IAsyncDisposable? coordinator = null;
            IDisposable? workingDirectoryLock = null;
            try
            {
                LogStart();
                workingDirectoryLock = steps.PrepareWorkingDirectory();
                var adapterDatabaseVersion = steps.CheckDatabaseVersions();
                var sourceName = await steps.CheckDatabaseAsync(work.Token);
                logger.Info($"The source, the MyGeotab database whose data the adapter database holds, is {sourceName}.");
                lease = await steps.TakeLeaseAsync(work.Token);
                coordinator = await steps.StartCoordinatorAsync(lease, work.Token);
                var destination = await steps.PrepareDestinationAsync(work.Token);
                var cycle = cycleFactory.Create(new PublishingContext(destination, sourceName, PublisherVersion, adapterDatabaseVersion, settings.DatabaseProviderType));
                logger.Info("The Cloud Analytics Publisher started.");
                await new PublisherLoop(cycle, TimeSpan.FromSeconds(settings.Files.MaxFileDelaySeconds), stopper, timeProvider).RunAsync(work.Token);
            }
            catch (StartupRefusedException exception)
            {
                stopper.RefuseStart(exception.Message);
            }
            catch (OperationCanceledException) when (work.Token.IsCancellationRequested)
            {
                // Stopping.
            }
            catch (Exception exception) when (coordinator == null)
            {
                stopper.RefuseStart($"A start-up step failed: {PublisherErrorClassifier.Describe(exception)}", exception);
            }
            catch (Exception exception)
            {
                stopper.StopAtOnce($"The publisher failed unexpectedly: {PublisherErrorClassifier.Describe(exception)}", exception);
            }
            finally
            {
                await ShutDownAsync(coordinator, lease);
                workingDirectoryLock?.Dispose();
            }
        }

        async Task ShutDownAsync(IAsyncDisposable? coordinator, PublisherLease? lease)
        {
            if (coordinator != null)
            {
                // The heartbeat stops before the release, so it can't renew the lease after it.
                await coordinator.DisposeAsync();
            }
            if (lease?.LeaseId != null)
            {
                try
                {
                    await lease.ReleaseAsync(CancellationToken.None);
                }
                catch (Exception exception)
                {
                    logger.Warn($"Couldn't release the lease on the adapter database: {PublisherErrorClassifier.Describe(exception)} It goes stale {PublisherLeaseStore.StaleAfterSeconds.ToString(CultureInfo.InvariantCulture)} seconds after its last heartbeat.");
                }
            }
            logger.Info($"The Cloud Analytics Publisher stopped, with exit code {stopper.ExitCode.ToString(CultureInfo.InvariantCulture)}.");
        }

        /// <summary>
        /// The publisher's version, which its files and its marker writes carry.
        /// </summary>
        internal static string PublisherVersion { get; } = typeof(PublisherService).Assembly.GetName().Version?.ToString() ?? "0.0.0.0";

        void LogStart()
        {
            logger.Info($"The Cloud Analytics Publisher {PublisherVersion} is starting against a {settings.DatabaseProviderType} adapter database.");
            logger.Info($"Destination: {DescribeDestination(settings.Destination)}.");
            var published = PublishedTables.All.Where(table => settings.Tables.TryGetValue(table.TableName, out var on) && on).Select(table => table.TableName).ToList();
            var notPublished = PublishedTables.All.Select(table => table.TableName).Except(published).ToList();
            logger.Info($"Tables published ({published.Count.ToString(CultureInfo.InvariantCulture)}): {DescribeList(published)}. Not published ({notPublished.Count.ToString(CultureInfo.InvariantCulture)}): {DescribeList(notPublished)}.");
            logger.Info($"Working directory: {settings.WorkingDirectory}.");
            if (settings.Reexport.IgnoredWithoutRequestId)
            {
                logger.Warn("PublisherSettings:Reexport names tables or a start, but its RequestId is empty, so no re-export is requested and they are ignored. Set a new RequestId to re-export, or clear Reexport:Tables and Reexport:From.");
            }
        }

        /// <summary>
        /// Describes the destination by its settings, none of which is a secret.
        /// </summary>
        internal static string DescribeDestination(DestinationSettings destination)
        {
            return destination.Type switch
            {
                DestinationType.S3 when destination.S3 is { } s3 =>
                    $"S3 bucket {s3.Bucket} in {s3.Region}, prefix {s3.Prefix ?? "(none)"}, AWS profile {s3.Profile ?? "(the default credential chain)"}",
                DestinationType.AdlsGen2 when destination.AdlsGen2 is { } adls =>
                    $"ADLS Gen2 account {adls.AccountName}, file system {adls.FileSystem}, directory {adls.Directory ?? "(the root)"}, credential {adls.Credential}" +
                    (adls.ManagedIdentityClientId != null ? $", client id {adls.ManagedIdentityClientId}" : string.Empty) +
                    (adls.DfsEndpoint != null ? $", DFS endpoint {DescribeEndpoint(adls.DfsEndpoint)}" : string.Empty) +
                    (adls.BlobEndpoint != null ? $", blob endpoint {DescribeEndpoint(adls.BlobEndpoint)}" : string.Empty) +
                    (adls.AuthorityHost != null ? $", authority host {DescribeEndpoint(adls.AuthorityHost)}" : string.Empty),
                DestinationType.Local when destination.Local is { } local =>
                    $"local folder {local.RootPath}",
                _ => destination.Type.ToString()
            };
        }

        // The address up to its path, so a query or fragment is never logged, though the settings refuse both anyway.
        static string DescribeEndpoint(Uri endpoint) => endpoint.GetLeftPart(UriPartial.Path);

        static string DescribeList(IReadOnlyCollection<string> names)
        {
            return names.Count == 0 ? "none" : string.Join(", ", names);
        }
    }
}
