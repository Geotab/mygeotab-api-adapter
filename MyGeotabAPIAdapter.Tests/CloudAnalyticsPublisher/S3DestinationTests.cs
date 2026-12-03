using Amazon.Runtime;
using Amazon.Runtime.Internal;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The destination contract on an S3 bucket: the real SDK client over the in-memory fake, under a prefix.
    /// </summary>
    public sealed class S3DestinationContractTests : DestinationContractTests
    {
        const string Prefix = "geotab/analytics";
        readonly FakeS3 store = new("amzn-s3-demo-bucket");
        readonly S3Destination destination;

        public S3DestinationContractTests()
        {
            destination = new S3Destination(store.Client(), store.Bucket, Prefix, TimeProvider.System);
        }

        protected override IDestination Destination => destination;

        protected override bool CanInjectFaults => true;

        protected override void InjectAmbiguousCreate(string path) => store.Inject(FakeS3Fault.DropAfterApplying, request => request.Method == "PUT" && request.Key == $"{Prefix}/{path}");

        protected override void InjectTransientFailure() => store.Inject(FakeS3Fault.Answer(HttpStatusCode.ServiceUnavailable, "SlowDown"));

        protected override void InjectAccessDenied() => store.CanWrite = false;

        protected override (IReadOnlyCollection<string> Deleted, IReadOnlyCollection<string> Replaced)? Mutations => (Relative(store.Deleted), Relative(store.Replaced));

        static List<string> Relative(IEnumerable<string> keys) => keys.Select(key => key.StartsWith(Prefix + "/", StringComparison.Ordinal) ? key[(Prefix.Length + 1)..] : key).ToList();
    }

    /// <summary>
    /// S3's own rules: what a publish sends, how 412, 409 and a rejected checksum are read, lookups that list first, the
    /// marker's 409 retried once, the probe's refusals, an unresolvable credential, and throttling, timeouts and dropped
    /// connections before and after the store applies a request.
    /// </summary>
    public sealed class S3DestinationTests : IDisposable
    {
        const string Prefix = "geotab/analytics";
        readonly string folder = Path.Combine(Path.GetTempPath(), "gcap-destination-tests", Guid.NewGuid().ToString("N"));
        readonly FakeS3 store = new("amzn-s3-demo-bucket");
        readonly S3Destination destination;

        public S3DestinationTests()
        {
            Directory.CreateDirectory(folder);
            destination = new S3Destination(store.Client(), store.Bucket, Prefix, TimeProvider.System);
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

        static string NewDataPath() => $"LogRecords2/2026/10/21/LogRecords2_20261021170000_0a1b2c3d4e5f_stream_{Guid.NewGuid():N}.parquet";

        (string Path, FileChecksums Checksums) LocalFile(string content) => DestinationTestFiles.Write(folder, content);

        [Fact]
        public async Task APublish_IsOneConditionalPut_SignedInChunks_CarryingTheRecordedSha256()
        {
            var path = NewDataPath();
            var file = LocalFile("PAR1 sent once PAR1");

            Assert.Equal(CreateFileOutcome.Created, (await destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token)).Outcome);

            var put = Assert.Single(store.Requests);
            Assert.Equal("PUT", put.Method);
            Assert.Equal($"{Prefix}/{path}", put.Key);
            Assert.Equal("*", put.Header("If-None-Match"));
            Assert.Equal(Convert.ToBase64String(Convert.FromHexString(file.Checksums.Sha256)), put.Header("x-amz-checksum-sha256"));
            Assert.Equal("SHA256", put.Header("x-amz-sdk-checksum-algorithm"));
            Assert.Equal("STREAMING-AWS4-HMAC-SHA256-PAYLOAD", put.Header("x-amz-content-sha256"));
            Assert.Null(put.Header("x-amz-trailer"));
            Assert.Equal(Encoding.UTF8.GetBytes("PAR1 sent once PAR1"), store.ContentOf($"{Prefix}/{path}"));
        }

        [Fact]
        public async Task AFileOfManyChunks_ArrivesWhole()
        {
            var path = NewDataPath();
            var bytes = RandomNumberGenerator.GetBytes(300_000);
            var file = DestinationTestFiles.Write(folder, bytes);

            await destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token);

            Assert.Equal(bytes, store.ContentOf($"{Prefix}/{path}"));
            Assert.True((await destination.GetFileAsync(path, Token)).Checksum.Matches(file.Checksums));
        }

        [Fact]
        public async Task ANameThatExists_IsLookedUpWithChecksumModeOn()
        {
            var path = NewDataPath();
            var file = LocalFile("PAR1 first PAR1");
            await destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token);
            store.ClearRequests();

            var again = await destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token);

            Assert.Equal(CreateFileOutcome.AlreadyExists, again.Outcome);
            Assert.Equal(new StoredChecksum(ChecksumAlgorithm.Sha256, file.Checksums.Sha256), again.ExistingChecksum);
            Assert.True(again.HoldsFile(file.Checksums));
            // The 412 is looked up as every lookup is: the exact key listed first, then read.
            Assert.Equal(["PUT", "GET", "HEAD"], store.Requests.Select(request => request.Method));
            Assert.Equal($"{Prefix}/{path}", store.Requests[1].Query["prefix"]);
            Assert.Equal("ENABLED", store.Requests[2].Header("x-amz-checksum-mode"));
        }

        [Fact]
        public async Task A409_IsLookedUp_AbsentMeansTransient_PresentMeansAlreadyThere()
        {
            var path = NewDataPath();
            var file = LocalFile("PAR1 conflicted PAR1");
            store.Inject(FakeS3Fault.Answer(HttpStatusCode.Conflict, "ConditionalRequestConflict"));

            var exception = await Assert.ThrowsAsync<DestinationException>(() => destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token));
            Assert.False(exception.IsPermanent);
            Assert.Contains("ConditionalRequestConflict", exception.Message);

            store.Seed($"{Prefix}/{path}", Encoding.UTF8.GetBytes("PAR1 conflicted PAR1"));
            store.Inject(FakeS3Fault.Answer(HttpStatusCode.Conflict, "ConditionalRequestConflict"));
            var result = await destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token);
            Assert.Equal(CreateFileOutcome.AlreadyExists, result.Outcome);
            Assert.True(result.HoldsFile(file.Checksums));
        }

        [Fact]
        public async Task A409_OnANameThatsMissing_ListsBeforeReading_SoAMissingKeyAnswered403IsStillTransient()
        {
            // S3 may answer 403, not 404, for a missing key under a ListBucket grant conditioned on the prefix.
            store.MissingKeyCountsListGrant = false;
            var path = NewDataPath();
            var file = LocalFile("PAR1 conflicted PAR1");
            store.Inject(FakeS3Fault.Answer(HttpStatusCode.Conflict, "ConditionalRequestConflict"));

            var exception = await Assert.ThrowsAsync<DestinationException>(() => destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token));

            Assert.Equal(["PUT", "GET"], store.Requests.Select(request => request.Method));
            Assert.Equal($"{Prefix}/{path}", store.Requests[1].Query["prefix"]);
            Assert.False(exception.IsPermanent);
            Assert.Contains("ConditionalRequestConflict", exception.Message);
            Assert.DoesNotContain("s3:PutObject", exception.Message);
        }

        [Fact]
        public async Task AnUnresolvableAwsCredential_IsPermanent_WithTheCredentialHint_AndSendsNothing()
        {
            var client = new PublisherS3Client(new FailingCredentials(S3Destination.UnresolvedCredentialsMessage + ". The credential providers used to search for credentials returned the following errors: (none found)"), S3Destination.CreateClientConfig(store.Region, new FakeS3HttpClientFactory(store)));
            var unresolved = new S3Destination(client, store.Bucket, Prefix, TimeProvider.System);

            var exception = await Assert.ThrowsAsync<DestinationException>(() => unresolved.ProbeAsync(Token));

            Assert.True(exception.IsPermanent);
            Assert.Contains("The publisher found no AWS credentials", exception.Message);
            Assert.Contains("or set Profile", exception.Message);
            Assert.Empty(store.Requests);
        }

        [Fact]
        public async Task AnotherAwsClientFailure_StaysTransient()
        {
            var client = new PublisherS3Client(new FailingCredentials("Unable to connect to the credential endpoint."), S3Destination.CreateClientConfig(store.Region, new FakeS3HttpClientFactory(store)));
            var failing = new S3Destination(client, store.Bucket, Prefix, TimeProvider.System);

            var exception = await Assert.ThrowsAsync<DestinationException>(() => failing.ProbeAsync(Token));

            Assert.False(exception.IsPermanent);
            Assert.DoesNotContain("The publisher found no AWS credentials", exception.Message);
            Assert.Empty(store.Requests);
        }

        [Fact]
        public void TheSdk_StillWordsAnUnresolvableCredentialAsTheDestinationExpects()
        {
            // Pins the message the destination matches: an SDK that rewords it fails here, not in production.
            var core = File.ReadAllBytes(typeof(AmazonClientException).Assembly.Location);
            var expected = Encoding.Unicode.GetBytes(S3Destination.UnresolvedCredentialsMessage);

            Assert.True(core.AsSpan().IndexOf(expected) >= 0, $"{typeof(AmazonClientException).Assembly.Location} no longer holds '{S3Destination.UnresolvedCredentialsMessage}'.");
        }

        /// <summary>
        /// Credentials the SDK can't resolve, as its default chain throws when no provider finds any.
        /// </summary>
        sealed class FailingCredentials(string message) : AWSCredentials
        {
            public override ImmutableCredentials GetCredentials() => throw new AmazonClientException(message);

            public override Task<ImmutableCredentials> GetCredentialsAsync() => throw new AmazonClientException(message);
        }

        [Theory]
        [InlineData("BadDigest")]
        [InlineData("XAmzContentChecksumMismatch")]
        public async Task AChecksumS3Rejects_OnAFileThatChanged_IsALocalFileChange(string code)
        {
            store.ChecksumMismatchCode = code;
            var path = NewDataPath();
            var file = LocalFile("PAR1 measured as built PAR1");
            await File.WriteAllTextAsync(file.Path, "PAR1 MEASURED as built PAR1", Token);
            Assert.Equal(file.Checksums.SizeBytes, new FileInfo(file.Path).Length);

            var exception = await Assert.ThrowsAsync<LocalFileChangedException>(() => destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token));
            Assert.Contains(code, exception.Message);
            Assert.Empty(store.Keys);
        }

        [Fact]
        public async Task AChecksumS3Rejects_OnAFileThatStillHashesAsRecorded_IsTransient()
        {
            var file = LocalFile("PAR1 damaged on the way PAR1");
            store.Inject(FakeS3Fault.Answer(HttpStatusCode.BadRequest, "BadDigest"));

            var exception = await Assert.ThrowsAsync<DestinationException>(() => destination.CreateFileIfAbsentAsync(NewDataPath(), file.Path, file.Checksums, Token));
            Assert.False(exception.IsPermanent);
            Assert.Contains("damaged on the way", exception.Message);
            Assert.Single(store.Requests);
        }

        /// <summary>
        /// A bucket no other test names, so what the network guard stopped for it is this test's alone.
        /// </summary>
        static FakeS3 OwnBucket() => new($"amzn-s3-demo-bucket-{Guid.NewGuid():N}");

        static List<string> StoppedFor(FakeS3 bucket) => NetworkGuard.Stopped.Where(line => line.Contains($"//{bucket.Bucket}.", StringComparison.Ordinal)).ToList();

        [Fact]
        public async Task TheStockClient_LooksTheBucketsRegionUpAfterA400_WhichTheGuardStops()
        {
            Assert.SkipUnless(NetworkGuard.IsActive, "A live store is configured, so the network guard is off.");
            var own = OwnBucket();
            var stock = new S3Destination(own.StockClient(), own.Bucket, Prefix, TimeProvider.System);
            var file = LocalFile("PAR1 its region looked up PAR1");
            own.Inject(FakeS3Fault.Answer(HttpStatusCode.BadRequest, "BadDigest"));

            await Assert.ThrowsAsync<DestinationException>(() => stock.CreateFileIfAbsentAsync(NewDataPath(), file.Path, file.Checksums, Token));

            // The S3 retry policy's presigned HEAD bucket, sent past the fake's transport over plain HTTP: what the
            // publisher's own client never sends, stopped by the guard before it left the machine. If a later SDK sends
            // it another way, this fails, and the guard needs updating.
            Assert.Contains(StoppedFor(own), line => line.StartsWith($"HEAD http://{own.Bucket}.s3.us-east-1.amazonaws.com/", StringComparison.Ordinal));
        }

        [Theory]
        [InlineData("data file", "BadDigest", 1)]
        [InlineData("data file", "XAmzContentChecksumMismatch", 1)]
        [InlineData("data file", "InvalidRequest", 1)]
        [InlineData("data file", "RequestTimeout", 3)]
        [InlineData("marker", "InvalidRequest", 1)]
        [InlineData("lookup", "InvalidRequest", 1)]
        [InlineData("probe", "InvalidRequest", 1)]
        public async Task AfterA400ThatNamesNoRegion_NothingLeavesTheMachine(string operation, string code, int answers)
        {
            Assert.SkipUnless(NetworkGuard.IsActive, "A live store is configured, so the network guard is off.");
            var own = OwnBucket();
            var target = new S3Destination(own.Client(), own.Bucket, Prefix, TimeProvider.System);
            var file = LocalFile("PAR1 refused with a 400 PAR1");
            for (var i = 0; i < answers; i++)
            {
                own.Inject(FakeS3Fault.Answer(HttpStatusCode.BadRequest, code));
            }
            Func<Task> call = operation switch
            {
                "data file" => () => target.CreateFileIfAbsentAsync(NewDataPath(), file.Path, file.Checksums, Token),
                "marker" => () => target.CreateMarkerAsync(Encoding.UTF8.GetBytes("{\"version\":1}"), Token),
                "lookup" => () => target.GetFileAsync(NewDataPath(), Token),
                _ => () => target.ProbeAsync(Token),
            };

            await Assert.ThrowsAsync<DestinationException>(call);

            // RequestTimeout is retried, the rest aren't; none is looked up.
            Assert.Equal(answers, own.Requests.Count);
            Assert.Empty(StoppedFor(own));
        }

        [Fact]
        public async Task ARequestTimeout_IsRetried_AndNothingLeavesTheMachine()
        {
            var own = OwnBucket();
            var target = new S3Destination(own.Client(), own.Bucket, Prefix, TimeProvider.System);
            var file = LocalFile("PAR1 timed out once PAR1");
            own.Inject(FakeS3Fault.Answer(HttpStatusCode.BadRequest, "RequestTimeout"));

            Assert.Equal(CreateFileOutcome.Created, (await target.CreateFileIfAbsentAsync(NewDataPath(), file.Path, file.Checksums, Token)).Outcome);

            Assert.Equal(["PUT", "PUT"], own.Requests.Select(request => request.Method));
            if (NetworkGuard.IsActive)
            {
                Assert.Empty(StoppedFor(own));
            }
        }

        [Fact]
        public async Task A400NamingTheBucketsRegion_FailsAtOnce_AsPermanent_WithTheRegionHint()
        {
            var own = OwnBucket();
            var target = new S3Destination(own.Client(), own.Bucket, Prefix, TimeProvider.System);
            var file = LocalFile("PAR1 signed for the wrong region PAR1");
            own.Inject(FakeS3Fault.AnswerNamingRegion(HttpStatusCode.BadRequest, "AuthorizationHeaderMalformed", "eu-west-1"));

            var exception = await Assert.ThrowsAsync<DestinationException>(() => target.CreateFileIfAbsentAsync(NewDataPath(), file.Path, file.Checksums, Token));

            // The S3 retry policy would sign the request again for the region named, and retry it. The publisher's
            // region is a setting to correct, so it's reported instead.
            Assert.True(exception.IsPermanent);
            Assert.Contains("AuthorizationHeaderMalformed", exception.Message);
            Assert.Contains("set Region to the bucket's own", exception.Message);
            Assert.Single(own.Requests);
        }

        [Fact]
        public void TheClient_RetriesThroughTheSdksGenericStandardPolicy_NotTheS3One()
        {
            // Pins the swap: an SDK whose pipeline no longer takes it fails here, as well as in the test that nothing
            // leaves the machine after a 400.
            using var client = store.Client();

            var policy = Assert.Single(client.RetryPolicies);
            Assert.Equal(typeof(StandardRetryPolicy), policy.GetType());
            Assert.Equal(2, policy.MaxRetries);
        }

        [Fact]
        public async Task AMissingLocalFile_IsALocalFileChange_AndNothingIsSent()
        {
            var file = LocalFile("PAR1 deleted before its publish PAR1");
            File.Delete(file.Path);

            await Assert.ThrowsAsync<LocalFileChangedException>(() => destination.CreateFileIfAbsentAsync(NewDataPath(), file.Path, file.Checksums, Token));
            Assert.Empty(store.Requests);
        }

        [Fact]
        public async Task Lookups_ListTheExactKeyFirst_ThenHeadOnlyWhatsListed()
        {
            var path = NewDataPath();
            Assert.Equal(DestinationFileState.Absent, await destination.GetFileAsync(path, Token));
            var list = Assert.Single(store.Requests);
            Assert.Equal("GET", list.Method);
            Assert.Equal($"{Prefix}/{path}", list.Query["prefix"]);
            Assert.Equal("1", list.Query["max-keys"]);

            // A longer key that begins with this one doesn't count as this one.
            store.Seed($"{Prefix}/{path}.partial", [1, 2, 3]);
            Assert.Equal(DestinationFileState.Absent, await destination.GetFileAsync(path, Token));

            var file = LocalFile("PAR1 listed PAR1");
            await destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token);
            store.ClearRequests();
            var state = await destination.GetFileAsync(path, Token);
            Assert.Equal(DestinationFileStatus.Complete, state.Status);
            Assert.Equal(["GET", "HEAD"], store.Requests.Select(request => request.Method));
        }

        [Fact]
        public async Task WithoutListBucket_ALookupFailsAsPermanent_NamingThePermission()
        {
            store.CanList = false;

            var exception = await Assert.ThrowsAsync<DestinationException>(() => destination.GetFileAsync(NewDataPath(), Token));
            Assert.True(exception.IsPermanent);
            Assert.Contains("s3:ListBucket", exception.Message);
            await Assert.ThrowsAsync<DestinationException>(() => destination.ReadMarkerAsync(Token));
        }

        [Fact]
        public async Task AnAbsentMarker_IsOneListing()
        {
            Assert.Null(await destination.ReadMarkerAsync(Token));
            var list = Assert.Single(store.Requests);
            Assert.Equal($"{Prefix}/_publisher/marker.json", list.Query["prefix"]);
        }

        [Fact]
        public async Task TheMarkersSwap_IsConditionedOnTheETag_AndCarriesItsSha256()
        {
            var version = await destination.CreateMarkerAsync(Encoding.UTF8.GetBytes("{\"version\":1}"), Token);
            store.ClearRequests();
            await destination.ReplaceMarkerAsync(Encoding.UTF8.GetBytes("{\"version\":2}"), version, Token);

            var put = Assert.Single(store.Requests);
            Assert.Equal(version, put.Header("If-Match"));
            Assert.Null(put.Header("If-None-Match"));
            Assert.Equal(Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes("{\"version\":2}"))), put.Header("x-amz-checksum-sha256"));
            Assert.Equal("application/json", put.Header("Content-Type"));
        }

        [Fact]
        public async Task AMarkerSwapMeetingA409_IsRetriedOnce_ThenTakenAsAConflict()
        {
            var version = await destination.CreateMarkerAsync(Encoding.UTF8.GetBytes("{\"version\":1}"), Token);
            store.Inject(FakeS3Fault.Answer(HttpStatusCode.Conflict, "ConditionalRequestConflict"));
            var second = await destination.ReplaceMarkerAsync(Encoding.UTF8.GetBytes("{\"version\":2}"), version, Token);
            Assert.Equal(second, (await destination.ReadMarkerAsync(Token)).Version);

            store.Inject(FakeS3Fault.Answer(HttpStatusCode.Conflict, "ConditionalRequestConflict"));
            store.Inject(FakeS3Fault.Answer(HttpStatusCode.Conflict, "ConditionalRequestConflict"));
            await Assert.ThrowsAsync<MarkerConflictException>(() => destination.ReplaceMarkerAsync(Encoding.UTF8.GetBytes("{\"version\":3}"), second, Token));
            Assert.Equal("{\"version\":2}", Encoding.UTF8.GetString((await destination.ReadMarkerAsync(Token)).Content));
        }

        [Fact]
        public async Task AMarkerSwapWhoseResponseWasLost_EndsAsAConflict_ForTheCallerToCheckItsWriteId()
        {
            var version = await destination.CreateMarkerAsync(Encoding.UTF8.GetBytes("{\"write_id\":\"a\"}"), Token);
            store.Inject(FakeS3Fault.DropAfterApplying, request => request.Method == "PUT");

            await Assert.ThrowsAsync<MarkerConflictException>(() => destination.ReplaceMarkerAsync(Encoding.UTF8.GetBytes("{\"write_id\":\"b\"}"), version, Token));
            Assert.Equal("{\"write_id\":\"b\"}", Encoding.UTF8.GetString((await destination.ReadMarkerAsync(Token)).Content));
        }

        [Fact]
        public async Task TheProbe_ListsTheControlFolder()
        {
            await destination.ProbeAsync(Token);

            var list = Assert.Single(store.Requests);
            Assert.Equal($"{Prefix}/_publisher/", list.Query["prefix"]);
            Assert.Empty(store.Keys);
        }

        [Fact]
        public async Task TheProbe_RefusesDeniedListing_AMissingBucket_AndTheWrongRegion()
        {
            store.CanList = false;
            var denied = await Assert.ThrowsAsync<DestinationException>(() => destination.ProbeAsync(Token));
            Assert.True(denied.IsPermanent);
            Assert.Contains("403 AccessDenied", denied.Message);
            Assert.Contains("s3:ListBucket", denied.Message);

            store.CanList = true;
            store.BucketExists = false;
            var missing = await Assert.ThrowsAsync<DestinationException>(() => destination.ProbeAsync(Token));
            Assert.True(missing.IsPermanent);
            Assert.Contains("NoSuchBucket", missing.Message);

            store.BucketExists = true;
            var elsewhere = new S3Destination(store.Client("eu-west-1"), store.Bucket, Prefix, TimeProvider.System);
            var redirected = await Assert.ThrowsAsync<DestinationException>(() => elsewhere.ProbeAsync(Token));
            Assert.True(redirected.IsPermanent);
            Assert.Contains("PermanentRedirect", redirected.Message);
            Assert.Contains("Region", redirected.Message);
        }

        /// <summary>
        /// Every request fails as .NET fails one whose host name doesn't resolve: no S3 answer at all. That is what a region
        /// name AWS doesn't have gives, such as <c>us-east1</c>, since its endpoint doesn't exist.
        /// </summary>
        sealed class UnresolvedHostHandler : HttpMessageHandler
        {
            public int Requests;

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref Requests);
                throw new HttpRequestException(HttpRequestError.NameResolutionError, $"No such host is known. ({request.RequestUri.Host}:443)", new SocketException((int)SocketError.HostNotFound));
            }
        }

        static S3Destination WithUnresolvedHost(UnresolvedHostHandler handler, string bucket, string region) =>
            new(new PublisherS3Client(new BasicAWSCredentials("AKIDEXAMPLE", "fake-secret-never-logged"), S3Destination.CreateClientConfig(region, new FakeS3HttpClientFactory(handler))), bucket, Prefix, TimeProvider.System);

        [Fact]
        public async Task TheProbe_RefusesAHostNameThatDoesntResolve_AsPermanent_NamingTheRegionSetting()
        {
            var handler = new UnresolvedHostHandler();
            var unknownRegion = WithUnresolvedHost(handler, store.Bucket, "us-east1");

            var exception = await Assert.ThrowsAsync<DestinationException>(() => unknownRegion.ProbeAsync(Token));

            Assert.True(handler.Requests > 0);
            Assert.True(exception.IsPermanent, exception.Message);
            Assert.Contains("PublisherSettings:Destination:S3:Region", exception.Message);
            Assert.Contains("'us-east1'", exception.Message);
            Assert.Contains("No such host is known", exception.Message);
        }

        [Fact]
        public async Task AHostNameThatDoesntResolve_OnceRunning_IsTransient()
        {
            // The probe passed, so the region's endpoint exists: a name that doesn't resolve later is the network's or DNS's
            // passing failure, retried with the publisher's back-off.
            var handler = new UnresolvedHostHandler();
            var running = WithUnresolvedHost(handler, store.Bucket, "us-east-1");

            var exception = await Assert.ThrowsAsync<DestinationException>(() => running.ReadMarkerAsync(Token));

            Assert.False(exception.IsPermanent, exception.Message);
            Assert.DoesNotContain("PublisherSettings:Destination:S3:Region", exception.Message);
        }

        [Fact]
        public async Task Throttling_IsRetriedByTheSdk_ThenReportedAsTransient()
        {
            var file = LocalFile("PAR1 throttled PAR1");
            store.Inject(FakeS3Fault.Answer(HttpStatusCode.ServiceUnavailable, "SlowDown"));
            Assert.Equal(CreateFileOutcome.Created, (await destination.CreateFileIfAbsentAsync(NewDataPath(), file.Path, file.Checksums, Token)).Outcome);
            Assert.Equal(2, store.Requests.Count);

            store.ClearRequests();
            for (var i = 0; i < 3; i++)
            {
                store.Inject(FakeS3Fault.Answer(HttpStatusCode.ServiceUnavailable, "SlowDown"));
            }
            var exception = await Assert.ThrowsAsync<DestinationException>(() => destination.CreateFileIfAbsentAsync(NewDataPath(), file.Path, file.Checksums, Token));
            Assert.False(exception.IsPermanent);
            Assert.Contains("503 SlowDown", exception.Message);
            Assert.Equal(3, store.Requests.Count);
        }

        [Fact]
        public async Task DroppedConnectionsAndTimeouts_AreReportedAsTransientDestinationFailures()
        {
            var file = LocalFile("PAR1 never answered PAR1");
            for (var i = 0; i < 3; i++)
            {
                store.Inject(FakeS3Fault.DropBeforeApplying);
            }
            var dropped = await Assert.ThrowsAsync<DestinationException>(() => destination.CreateFileIfAbsentAsync(NewDataPath(), file.Path, file.Checksums, Token));
            Assert.False(dropped.IsPermanent);

            for (var i = 0; i < 3; i++)
            {
                store.Inject(FakeS3Fault.TimeOut);
            }
            var timedOut = await Assert.ThrowsAsync<DestinationException>(() => destination.CreateFileIfAbsentAsync(NewDataPath(), file.Path, file.Checksums, Token));
            Assert.False(timedOut.IsPermanent);
            Assert.Empty(store.Keys);
        }

        [Fact]
        public async Task ACommitWhoseResponseWasLost_IsMetByTheSdksRetry_AndEndsWithOneFile()
        {
            var path = NewDataPath();
            var file = LocalFile("PAR1 committed then dropped PAR1");
            store.Inject(FakeS3Fault.DropAfterApplying);

            var result = await destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token);

            Assert.Equal(CreateFileOutcome.AlreadyExists, result.Outcome);
            Assert.True(result.HoldsFile(file.Checksums));
            Assert.Equal(["PUT", "PUT", "GET", "HEAD"], store.Requests.Select(request => request.Method));
            Assert.Equal([$"{Prefix}/{path}"], store.Keys);
            Assert.Empty(store.Replaced);
        }

        [Fact]
        public async Task AnObjectWithoutASha256_IsReportedWithNone_WhichNeverMatches()
        {
            var path = NewDataPath();
            var file = LocalFile("PAR1 put by another writer PAR1");
            store.Seed($"{Prefix}/{path}", Encoding.UTF8.GetBytes("PAR1 put by another writer PAR1"), withSha256: false);

            var result = await destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token);
            Assert.Equal(CreateFileOutcome.AlreadyExists, result.Outcome);
            Assert.Null(result.ExistingChecksum);
            Assert.False(result.HoldsFile(file.Checksums));
            Assert.Null((await destination.GetFileAsync(path, Token)).Checksum);
        }

        [Fact]
        public async Task RacingPublishesOfOneName_LeaveOneFile()
        {
            var path = NewDataPath();
            var files = Enumerable.Range(0, 8).Select(i => LocalFile($"PAR1 racer {i} PAR1")).ToList();

            var results = await Task.WhenAll(files.Select(file => destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token)));

            Assert.Single(results, result => result.Outcome == CreateFileOutcome.Created);
            var winner = files[Array.FindIndex(results, result => result.Outcome == CreateFileOutcome.Created)];
            Assert.All(results.Where(result => result.Outcome == CreateFileOutcome.AlreadyExists), result => Assert.True(result.ExistingChecksum.Matches(winner.Checksums)));
            Assert.Empty(store.Replaced);
        }

        [Fact]
        public async Task AtTheBucketsRoot_AKeyIsThePath_AndTheDescriptionNamesNoCredential()
        {
            var atRoot = new S3Destination(store.Client(), store.Bucket, "/", TimeProvider.System);
            var path = NewDataPath();
            var file = LocalFile("PAR1 at the root PAR1");

            await atRoot.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token);

            Assert.Equal([path], store.Keys);
            Assert.Equal("S3 bucket amzn-s3-demo-bucket", atRoot.Description);
            Assert.Equal("S3 bucket amzn-s3-demo-bucket, prefix geotab/analytics/", destination.Description);
            Assert.DoesNotContain("AKIDEXAMPLE", destination.Description);
        }
    }
}
