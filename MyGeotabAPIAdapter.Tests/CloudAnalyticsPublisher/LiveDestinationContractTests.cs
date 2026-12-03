using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations;
using System;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The destination contract on a real S3 bucket, through the publisher's own factory, when one is configured:
    /// <c>MYGEOTABAPIADAPTER_TEST_S3_BUCKET</c> and <c>MYGEOTABAPIADAPTER_TEST_S3_REGION</c>, with
    /// <c>MYGEOTABAPIADAPTER_TEST_S3_PROFILE</c> optional and <c>MYGEOTABAPIADAPTER_TEST_S3_PREFIX</c> the folder each
    /// test's own prefix goes under (<c>gcap-contract-tests</c> by default). Nothing may delete, so every test leaves its
    /// objects under a fresh prefix. Skipped when no bucket is configured; the network guard is off when one is.
    /// </summary>
    public sealed class LiveS3DestinationContractTests : DestinationContractTests
    {
        const string Variables = "MYGEOTABAPIADAPTER_TEST_S3_BUCKET and MYGEOTABAPIADAPTER_TEST_S3_REGION";
        readonly IDestination destination;

        public LiveS3DestinationContractTests()
        {
            var bucket = Environment.GetEnvironmentVariable("MYGEOTABAPIADAPTER_TEST_S3_BUCKET");
            var region = Environment.GetEnvironmentVariable("MYGEOTABAPIADAPTER_TEST_S3_REGION");
            if (string.IsNullOrWhiteSpace(bucket) || string.IsNullOrWhiteSpace(region))
            {
                return;
            }
            var parent = Environment.GetEnvironmentVariable("MYGEOTABAPIADAPTER_TEST_S3_PREFIX");
            var prefix = $"{(string.IsNullOrWhiteSpace(parent) ? "gcap-contract-tests" : parent.Trim('/'))}/{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}";
            var profile = Environment.GetEnvironmentVariable("MYGEOTABAPIADAPTER_TEST_S3_PROFILE");
            destination = DestinationFactory.Create(new DestinationSettings(DestinationType.S3, new S3DestinationSettings(bucket, prefix, region, string.IsNullOrWhiteSpace(profile) ? null : profile), null, null), TimeProvider.System);
        }

        protected override IDestination Destination
        {
            get
            {
                if (destination == null)
                {
                    Assert.Skip($"No live S3 bucket is configured ({Variables}).");
                }
                return destination;
            }
        }
    }

    /// <summary>
    /// The destination contract on a real ADLS Gen2 account, through the publisher's own factory, when one is
    /// configured: <c>MYGEOTABAPIADAPTER_TEST_ADLS_ACCOUNT</c> and <c>MYGEOTABAPIADAPTER_TEST_ADLS_FILESYSTEM</c>, with
    /// <c>MYGEOTABAPIADAPTER_TEST_ADLS_CREDENTIAL</c> one of the settings' credentials (<c>AzureCli</c> by default),
    /// <c>MYGEOTABAPIADAPTER_TEST_ADLS_MANAGEDIDENTITYCLIENTID</c>, <c>MYGEOTABAPIADAPTER_TEST_ADLS_DFSENDPOINT</c> and
    /// <c>MYGEOTABAPIADAPTER_TEST_ADLS_AUTHORITYHOST</c> optional, and <c>MYGEOTABAPIADAPTER_TEST_ADLS_DIRECTORY</c> the
    /// folder each test's own directory goes under (<c>gcap-contract-tests</c> by default). Nothing may delete, so every
    /// test leaves its files under a fresh directory. Skipped when no account is configured; the network guard is off
    /// when one is.
    /// </summary>
    public sealed class LiveAdlsGen2DestinationContractTests : DestinationContractTests
    {
        const string Variables = "MYGEOTABAPIADAPTER_TEST_ADLS_ACCOUNT and MYGEOTABAPIADAPTER_TEST_ADLS_FILESYSTEM";
        readonly IDestination destination;

        public LiveAdlsGen2DestinationContractTests()
        {
            var account = Variable("ACCOUNT");
            var fileSystem = Variable("FILESYSTEM");
            if (account == null || fileSystem == null)
            {
                return;
            }
            var parent = Variable("DIRECTORY");
            var directory = $"{(parent == null ? "gcap-contract-tests" : parent.Trim('/'))}/{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}";
            var credential = Variable("CREDENTIAL") is { } name ? Enum.Parse<AdlsGen2Credential>(name, ignoreCase: true) : AdlsGen2Credential.AzureCli;
            var dfsEndpoint = Variable("DFSENDPOINT") is { } dfs ? new Uri(dfs) : null;
            var authorityHost = Variable("AUTHORITYHOST") is { } authority ? new Uri(authority) : null;
            destination = DestinationFactory.Create(new DestinationSettings(DestinationType.AdlsGen2, null, new AdlsGen2DestinationSettings(account, fileSystem, directory, credential, Variable("MANAGEDIDENTITYCLIENTID"), dfsEndpoint, null, authorityHost), null), TimeProvider.System);
        }

        static string Variable(string name) => Environment.GetEnvironmentVariable($"MYGEOTABAPIADAPTER_TEST_ADLS_{name}") is { } value && string.IsNullOrWhiteSpace(value) == false ? value : null;

        protected override IDestination Destination
        {
            get
            {
                if (destination == null)
                {
                    Assert.Skip($"No live ADLS Gen2 account is configured ({Variables}).");
                }
                return destination;
            }
        }
    }
}
