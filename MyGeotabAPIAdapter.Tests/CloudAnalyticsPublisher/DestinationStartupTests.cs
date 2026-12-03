using Azure.Identity;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Startup;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The destination at start-up: the factory builds what the settings name without sending anything, with the one
    /// Entra ID credential they name, and refuses a profile that doesn't exist or a Blob endpoint it can't derive; step 9
    /// probes it and refuses the start when it can't be built or used, saying whether a later start may succeed; step
    /// 13's sweep deletes a crash's temporary files, and its failure only warns.
    /// </summary>
    public sealed class DestinationStartupTests : IDisposable
    {
        readonly string folder = Path.Combine(Path.GetTempPath(), "gcap-destination-tests", Guid.NewGuid().ToString("N"));

        public DestinationStartupTests()
        {
            Directory.CreateDirectory(folder);
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (IOException)
            {
            }
        }

        static CancellationToken Token => TestContext.Current.CancellationToken;

        sealed class Factory(Func<IDestination> create) : IDestinationFactory
        {
            public IDestination Create() => create();
        }

        /// <summary>
        /// A destination whose probe and sweep fail as told; nothing else is called.
        /// </summary>
        sealed class FailingDestination(Exception probeFailure = null, Exception sweepFailure = null) : IDestination
        {
            public string Description => "S3 bucket amzn-s3-demo-bucket";
            public Task ProbeAsync(CancellationToken cancellationToken) => probeFailure == null ? Task.CompletedTask : Task.FromException(probeFailure);
            public Task<int> DeleteLeftoverTemporaryFilesAsync(CancellationToken cancellationToken) => sweepFailure == null ? Task.FromResult(0) : Task.FromException<int>(sweepFailure);
            public Task<MarkerState> ReadMarkerAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
            public Task<string> CreateMarkerAsync(ReadOnlyMemory<byte> content, CancellationToken cancellationToken) => throw new NotSupportedException();
            public Task<string> ReplaceMarkerAsync(ReadOnlyMemory<byte> content, string expectedVersion, CancellationToken cancellationToken) => throw new NotSupportedException();
            public Task<DestinationFileState> GetFileAsync(string path, CancellationToken cancellationToken) => throw new NotSupportedException();
            public Task<DestinationFileState> AnnounceFileAsync(string path, FileChecksums checksums, CancellationToken cancellationToken) => throw new NotSupportedException();
            public Task<CreateFileResult> CreateFileIfAbsentAsync(string path, string localFile, FileChecksums checksums, CancellationToken cancellationToken) => throw new NotSupportedException();
        }

        [Fact]
        public void TheFactory_BuildsALocalDestinationOnItsRoot()
        {
            var root = Path.Combine(folder, "out");

            var destination = DestinationFactory.Create(new DestinationSettings(DestinationType.Local, null, null, new LocalDestinationSettings(root)), TimeProvider.System);

            Assert.IsType<LocalDestination>(destination);
            Assert.Equal($"local folder {root}", destination.Description);
            Assert.False(Directory.Exists(root));
        }

        [Fact]
        public void TheFactory_BuildsAnS3DestinationForItsBucketAndPrefix_WithoutSendingAnything()
        {
            var destination = DestinationFactory.Create(new DestinationSettings(DestinationType.S3, new S3DestinationSettings("amzn-s3-demo-bucket", "/geotab/", "eu-west-1", null), null, null), TimeProvider.System);

            // The publisher's own client, which never looks the bucket's region up on its own.
            Assert.IsType<PublisherS3Client>(Assert.IsType<S3Destination>(destination).Client);
            Assert.Equal("S3 bucket amzn-s3-demo-bucket, prefix geotab/", destination.Description);
        }

        [Fact]
        public void TheFactory_WarnsOfAnS3RegionThisBuildDoesntKnow_AndBuildsTheDestinationAnyway()
        {
            // A region newer than this build must still work, so an unknown name is only a warning; a mistyped one then fails
            // the probe, which names the setting. The name looked up first, as building a client for it does: the SDK then
            // lists it among its regions, and the warning must not depend on whether anything in the process looked it up.
            S3Destination.CreateClientConfig("us-east1");
            using var capture = new LogLineCapture(typeof(DestinationFactory));

            var destination = DestinationFactory.Create(new DestinationSettings(DestinationType.S3, new S3DestinationSettings("amzn-s3-demo-bucket", null, "us-east1", null), null, null), TimeProvider.System);

            Assert.IsType<S3Destination>(destination);
            var warning = Assert.Single(capture.Lines, line => line.StartsWith("WARN|", StringComparison.Ordinal));
            Assert.Contains("PublisherSettings:Destination:S3:Region", warning);
            Assert.Contains("'us-east1'", warning);
        }

        [Fact]
        public void TheFactory_DoesntWarnOfAnS3RegionThisBuildKnows()
        {
            using var capture = new LogLineCapture(typeof(DestinationFactory));

            DestinationFactory.Create(new DestinationSettings(DestinationType.S3, new S3DestinationSettings("amzn-s3-demo-bucket", null, "eu-west-1", null), null, null), TimeProvider.System);
            DestinationFactory.Create(new DestinationSettings(DestinationType.S3, new S3DestinationSettings("amzn-s3-demo-bucket", null, "us-gov-west-1", null), null, null), TimeProvider.System);

            Assert.DoesNotContain(capture.Lines, line => line.StartsWith("WARN|", StringComparison.Ordinal));
        }

        [Fact]
        public void TheFactory_DoesntWarnOfAnS3RegionThisBuildKnows_TypedInAnotherCase()
        {
            // The SDK looks a region's name up whatever its case, so the client gets the region's endpoint and works.
            Assert.Equal("us-east-1", S3Destination.CreateClientConfig("US-East-1").RegionEndpoint.SystemName);
            using var capture = new LogLineCapture(typeof(DestinationFactory));

            DestinationFactory.Create(new DestinationSettings(DestinationType.S3, new S3DestinationSettings("amzn-s3-demo-bucket", null, "US-East-1", null), null, null), TimeProvider.System);

            Assert.DoesNotContain(capture.Lines, line => line.StartsWith("WARN|", StringComparison.Ordinal));
        }

        [Fact]
        public void TheFactory_RefusesAnAwsProfileThatDoesntExist_AsPermanent()
        {
            var profile = $"gcap-test-missing-profile-{Guid.NewGuid():N}";

            var exception = Assert.Throws<DestinationException>(() => DestinationFactory.Create(new DestinationSettings(DestinationType.S3, new S3DestinationSettings("amzn-s3-demo-bucket", null, "us-east-1", profile), null, null), TimeProvider.System));

            Assert.True(exception.IsPermanent);
            Assert.Contains(profile, exception.Message);
            Assert.Contains("PublisherSettings:Destination:S3:Profile", exception.Message);
        }

        [Fact]
        public void TheFactory_RefusesSettingsWithoutTheirSection_AsPermanent()
        {
            var exception = Assert.Throws<DestinationException>(() => DestinationFactory.Create(new DestinationSettings(DestinationType.S3, null, null, null), TimeProvider.System));
            Assert.True(exception.IsPermanent);
            Assert.True(Assert.Throws<DestinationException>(() => DestinationFactory.Create(new DestinationSettings(DestinationType.AdlsGen2, null, null, null), TimeProvider.System)).IsPermanent);
        }

        static AdlsGen2DestinationSettings Adls(AdlsGen2Credential credential = AdlsGen2Credential.ManagedIdentity, string clientId = null, Uri dfsEndpoint = null, Uri blobEndpoint = null) => new("gcapfakeaccount", "analytics", "/geotab/", credential, clientId, dfsEndpoint, blobEndpoint, null);

        [Fact]
        public void TheFactory_BuildsAnAdlsGen2DestinationForItsAccountFileSystemAndDirectory_WithoutSendingAnything()
        {
            var destination = DestinationFactory.Create(new DestinationSettings(DestinationType.AdlsGen2, null, Adls(), null), TimeProvider.System);

            Assert.IsType<AdlsGen2Destination>(destination);
            Assert.Equal("ADLS Gen2 account gcapfakeaccount, file system analytics, directory geotab/", destination.Description);
        }

        [Theory]
        [InlineData(AdlsGen2Credential.ManagedIdentity, null, typeof(ManagedIdentityCredential))]
        [InlineData(AdlsGen2Credential.ManagedIdentity, "00000000-0000-0000-0000-0000000000a1", typeof(ManagedIdentityCredential))]
        [InlineData(AdlsGen2Credential.WorkloadIdentity, null, typeof(WorkloadIdentityCredential))]
        [InlineData(AdlsGen2Credential.EnvironmentServicePrincipal, null, typeof(EnvironmentCredential))]
        [InlineData(AdlsGen2Credential.AzureCli, null, typeof(AzureCliCredential))]
        public void TheFactory_UsesTheOneCredentialTheSettingsName(AdlsGen2Credential credential, string clientId, Type expected)
        {
            Assert.IsType(expected, DestinationFactory.CredentialFor(Adls(credential, clientId)));
        }

        [Fact]
        public void TheFactory_NeedsTheBlobEndpoint_WhenTheDataLakeEndpointHasNoDfs()
        {
            var custom = new Uri("https://storage.contoso.example/");

            var exception = Assert.Throws<DestinationException>(() => DestinationFactory.Create(new DestinationSettings(DestinationType.AdlsGen2, null, Adls(dfsEndpoint: custom), null), TimeProvider.System));

            Assert.True(exception.IsPermanent);
            Assert.Contains("PublisherSettings:Destination:AdlsGen2:BlobEndpoint", exception.Message);
            Assert.IsType<AdlsGen2Destination>(DestinationFactory.Create(new DestinationSettings(DestinationType.AdlsGen2, null, Adls(dfsEndpoint: custom, blobEndpoint: new Uri("https://blobs.contoso.example/")), null), TimeProvider.System));
        }

        [Fact]
        public async Task StepNine_BuildsAndProbesTheDestination()
        {
            var root = Path.Combine(folder, "out");

            var destination = await DestinationCheck.PrepareAsync(new Factory(() => new LocalDestination(root, LocalFileSystems.ForCurrentPlatform(), TimeProvider.System)), Token);

            Assert.Equal($"local folder {root}", destination.Description);
            Assert.True(Directory.Exists(Path.Combine(root, "_publisher", "tmp")));
        }

        [Fact]
        public async Task StepNine_RefusesTheStartWhenTheDestinationCantBeBuilt()
        {
            var factory = new Factory(() => throw new DestinationException("The AWS profile 'analytics' that PublisherSettings:Destination:S3:Profile names isn't in the shared credentials or config file of the account the publisher runs as.", isPermanent: true));

            var exception = await Assert.ThrowsAsync<StartupRefusedException>(() => DestinationCheck.PrepareAsync(factory, Token));

            Assert.StartsWith("The destination can't be used: The AWS profile 'analytics'", exception.Message);
        }

        [Fact]
        public async Task StepNine_RefusesTheStart_WhenBuildingTheDestinationFailsInAnyOtherWay()
        {
            var factory = new Factory(() => throw new UriFormatException("Invalid URI: The hostname could not be parsed."));

            var exception = await Assert.ThrowsAsync<StartupRefusedException>(() => DestinationCheck.PrepareAsync(factory, Token));

            Assert.Equal("The destination can't be built from its settings: UriFormatException: Invalid URI: The hostname could not be parsed.", exception.Message);
            Assert.IsType<UriFormatException>(exception.InnerException);
            await Assert.ThrowsAsync<OperationCanceledException>(() => DestinationCheck.PrepareAsync(new Factory(() => throw new OperationCanceledException()), Token));
        }

        [Fact]
        public async Task StepNine_RefusesTheStartWhenTheProbeFails_SayingWhetherALaterStartMaySucceed()
        {
            var refused = await Assert.ThrowsAsync<StartupRefusedException>(() => DestinationCheck.PrepareAsync(new Factory(() => new FailingDestination(new DestinationException("Listing failed: S3 answered 403 AccessDenied.", isPermanent: true))), Token));
            Assert.Equal("The destination, S3 bucket amzn-s3-demo-bucket, can't be used: Listing failed: S3 answered 403 AccessDenied.", refused.Message);

            var passing = await Assert.ThrowsAsync<StartupRefusedException>(() => DestinationCheck.PrepareAsync(new Factory(() => new FailingDestination(new DestinationException("Listing failed: S3 answered 503 SlowDown.", isPermanent: false))), Token));
            Assert.EndsWith("starting again later may succeed.", passing.Message);
        }

        [Fact]
        public async Task StepNine_RefusesTheStart_WhenTheAdlsGen2CredentialCantSignIn()
        {
            Assert.SkipWhen(Environment.GetEnvironmentVariable("AZURE_TENANT_ID") != null || Environment.GetEnvironmentVariable("AZURE_CLIENT_ID") != null, "AZURE_* variables are set, so the environment's service principal is configured.");
            // Hosts under .example, which no one can own: nothing could be reached even if the credential signed in.
            var settings = new AdlsGen2DestinationSettings("gcapfakeaccount", "analytics", null, AdlsGen2Credential.EnvironmentServicePrincipal, null, new Uri("https://gcapfakeaccount.dfs.contoso.example/"), null, new Uri("https://login.contoso.example/"));
            var factory = new Factory(() => DestinationFactory.Create(new DestinationSettings(DestinationType.AdlsGen2, null, settings, null), TimeProvider.System));

            var exception = await Assert.ThrowsAsync<StartupRefusedException>(() => DestinationCheck.PrepareAsync(factory, Token));

            Assert.StartsWith("The destination, ADLS Gen2 account gcapfakeaccount, file system analytics, can't be used: Creating the folder analytics/_publisher/tmp on ADLS Gen2 account gcapfakeaccount failed: CredentialUnavailableException", exception.Message);
            Assert.DoesNotContain("may succeed", exception.Message);
        }

        [Fact]
        public async Task StepThirteen_DeletesACrashsTemporaryFiles_AndAFailureOnlyWarns()
        {
            var root = Path.Combine(folder, "out");
            var destination = new LocalDestination(root, LocalFileSystems.ForCurrentPlatform(), TimeProvider.System);
            await destination.ProbeAsync(Token);
            var leftover = Path.Combine(root, "_publisher", "tmp", "0123456789abcdef0123456789abcdef.tmp");
            await File.WriteAllTextAsync(leftover, "PAR1 half a file", Token);

            await DestinationCheck.CleanUpAsync(destination, Token);
            Assert.False(File.Exists(leftover));

            await DestinationCheck.CleanUpAsync(new FailingDestination(sweepFailure: new DestinationException("Deleting the temporary file failed: access denied.", isPermanent: true)), Token);
        }
    }
}
