using Amazon.Runtime;
using Amazon.Runtime.CredentialManagement;
using Azure.Core;
using Azure.Identity;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration;
using NLog;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations
{
    /// <summary>
    /// Builds the destination the settings name.
    /// </summary>
    public interface IDestinationFactory
    {
        /// <summary>
        /// Builds the destination. Nothing is sent to it; its probe is the first request.
        /// </summary>
        /// <exception cref="DestinationException">The settings name a credential that doesn't exist, or a destination
        /// this build can't write to.</exception>
        IDestination Create();
    }

    /// <summary>
    /// The <see cref="IDestinationFactory"/>: the local destination on this platform's calls; S3 through a
    /// <see cref="PublisherS3Client"/> with the bucket's region and either the AWS default credential chain or the named
    /// profile, which must exist in the shared credentials or config file; ADLS Gen2 with its endpoints and the one
    /// Entra ID credential the settings name.
    /// </summary>
    public sealed class DestinationFactory : IDestinationFactory
    {
        static readonly Logger logger = LogManager.GetCurrentClassLogger();

        readonly DestinationSettings settings;
        readonly TimeProvider timeProvider;

        /// <summary>
        /// Initializes a new instance of the <see cref="DestinationFactory"/> class.
        /// </summary>
        public DestinationFactory(PublisherSettings settings, TimeProvider timeProvider)
        {
            this.settings = settings.Destination;
            this.timeProvider = timeProvider;
        }

        /// <inheritdoc/>
        public IDestination Create() => Create(settings, timeProvider);

        /// <summary>
        /// Builds the destination <paramref name="settings"/> name.
        /// </summary>
        /// <exception cref="DestinationException">They name a credential that doesn't exist, or a destination this build
        /// can't write to.</exception>
        public static IDestination Create(DestinationSettings settings, TimeProvider timeProvider)
        {
            return settings.Type switch
            {
                DestinationType.Local when settings.Local is { } local => new LocalDestination(local.RootPath, LocalFileSystems.ForCurrentPlatform(), timeProvider),
                DestinationType.S3 when settings.S3 is { } s3 => CreateS3(s3, timeProvider),
                DestinationType.AdlsGen2 when settings.AdlsGen2 is { } adls => CreateAdlsGen2(adls),
                _ => throw new DestinationException($"The {settings.Type} destination's settings are missing.", isPermanent: true)
            };
        }

        /// <summary>
        /// The ADLS Gen2 destination: the Data Lake endpoint (the public cloud's unless set), the Blob endpoint (derived
        /// from it unless set) and the one credential the settings name.
        /// </summary>
        static IDestination CreateAdlsGen2(AdlsGen2DestinationSettings adls)
        {
            var dfsEndpoint = adls.DfsEndpoint ?? new Uri($"https://{adls.AccountName}.dfs.core.windows.net");
            var blobEndpoint = adls.BlobEndpoint ?? AdlsGen2Destination.BlobEndpointFor(dfsEndpoint);
            return AdlsGen2Destination.Create(adls.AccountName, dfsEndpoint, blobEndpoint, adls.FileSystem, adls.Directory, CredentialFor(adls));
        }

        /// <summary>
        /// The Entra ID credential the settings name, with the authority host where it takes one.
        /// </summary>
        internal static TokenCredential CredentialFor(AdlsGen2DestinationSettings adls)
        {
            var authorityHost = adls.AuthorityHost ?? AzureAuthorityHosts.AzurePublicCloud;
            return adls.Credential switch
            {
                AdlsGen2Credential.ManagedIdentity => new ManagedIdentityCredential(adls.ManagedIdentityClientId == null ? ManagedIdentityId.SystemAssigned : ManagedIdentityId.FromUserAssignedClientId(adls.ManagedIdentityClientId)),
                AdlsGen2Credential.WorkloadIdentity => new WorkloadIdentityCredential(new WorkloadIdentityCredentialOptions { AuthorityHost = authorityHost }),
                AdlsGen2Credential.EnvironmentServicePrincipal => new EnvironmentCredential(new EnvironmentCredentialOptions { AuthorityHost = authorityHost }),
                AdlsGen2Credential.AzureCli => new AzureCliCredential(new AzureCliCredentialOptions { AuthorityHost = authorityHost }),
                _ => throw new DestinationException($"The ADLS Gen2 credential {adls.Credential} isn't one this build knows.", isPermanent: true)
            };
        }

        /// <summary>
        /// The S3 destination: a <see cref="PublisherS3Client"/>, so the SDK never looks the bucket's region up on its own,
        /// with the default credential chain or the named profile. A region this build's AWS SDK doesn't know is only a
        /// warning, since a region newer than the build must work; a mistyped one fails the probe, which names the setting.
        /// </summary>
        static IDestination CreateS3(S3DestinationSettings s3, TimeProvider timeProvider)
        {
            if (S3Destination.IsKnownRegion(s3.Region) == false)
            {
                logger.Warn($"PublisherSettings:Destination:S3:Region is '{s3.Region}', which isn't a region this build of the publisher knows. A region newer than this build works; otherwise check the setting: a region name AWS doesn't have has no endpoint, and the destination's probe fails.");
            }
            var config = S3Destination.CreateClientConfig(s3.Region);
            if (s3.Profile == null)
            {
                return new S3Destination(new PublisherS3Client(config), s3.Bucket, s3.Prefix, timeProvider);
            }
            if (new CredentialProfileStoreChain().TryGetAWSCredentials(s3.Profile, out AWSCredentials credentials) == false)
            {
                throw new DestinationException($"The AWS profile '{s3.Profile}' that PublisherSettings:Destination:S3:Profile names isn't in the shared credentials or config file of the account the publisher runs as.", isPermanent: true);
            }
            return new S3Destination(new PublisherS3Client(credentials, config), s3.Bucket, s3.Prefix, timeProvider);
        }
    }
}
