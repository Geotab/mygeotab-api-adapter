using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using S3ChecksumAlgorithm = Amazon.S3.ChecksumAlgorithm;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations
{
    /// <summary>
    /// An Amazon S3 bucket, under an optional prefix.
    /// <list type="bullet">
    /// <item>A file is one PutObject with <c>If-None-Match: *</c> and its SHA-256 as <c>x-amz-checksum-sha256</c>, which
    /// S3 verifies on receipt and keeps with the object. S3 adds an object only once it's complete, so a name that exists
    /// holds a complete file. A 412 means the name exists, or a concurrent conditional write finished first; a 409 is a
    /// conflicting operation. Either way a lookup, ending in HeadObject with checksum mode on, says what's there. A
    /// rejected checksum means the local file changed after it was built, unless it still hashes as recorded, when the
    /// bytes were damaged on the way.</item>
    /// <item>The marker is read with GetObject, created with <c>If-None-Match: *</c> and swapped with
    /// <c>If-Match: &lt;ETag&gt;</c>; its version is its ETag. A 409 is retried once, a second later.</item>
    /// <item>Lookups list first: ListObjectsV2 on the exact key, then HeadObject or GetObject only when it's listed. So
    /// an absent name never depends on whether S3 counts a ListBucket grant limited to the prefix when it chooses between
    /// 404 and 403 for a missing key.</item>
    /// <item>The probe lists <c>_publisher/</c>: the credentials, the bucket, its region and the ListBucket grant.
    /// Writing is first tried by the first marker write, which comes before any data file, since a write probe would
    /// leave an object nothing may delete.</item>
    /// </list>
    /// </summary>
    public sealed class S3Destination : IDestination
    {
        /// <summary>
        /// How long one request may take before it fails as transient: a 1 GiB file at about 0.6 MB/s still fits.
        /// </summary>
        public static readonly TimeSpan RequestTimeout = TimeSpan.FromMinutes(30);

        static readonly TimeSpan ConflictRetryDelay = TimeSpan.FromSeconds(1);
        const string PermissionsHint = " The publisher needs s3:PutObject and s3:GetObject on its root, and s3:ListBucket on the prefix.";
        const string RegionHint = " The bucket is in another region: set Region to the bucket's own.";
        const string NoCredentialsHint = " The publisher found no AWS credentials: give the account it runs as credentials the AWS default chain finds (environment, shared files, or an instance or task role), or set Profile.";

        /// <summary>
        /// How the SDK's message begins when no credential provider found credentials; a test pins it to the SDK.
        /// </summary>
        internal const string UnresolvedCredentialsMessage = "Failed to resolve AWS credentials";

        /// <summary>
        /// The system names of the regions this build's AWS SDK knows, read before this class looks any region up:
        /// <see cref="RegionEndpoint.EnumerableAllRegions"/> also lists every name looked up since, since
        /// <see cref="RegionEndpoint.GetBySystemName(string)"/> adds a name it doesn't know. Compared ignoring case, as
        /// <see cref="RegionEndpoint.GetBySystemName(string)"/> compares them.
        /// </summary>
        static readonly HashSet<string> KnownRegions;

        static S3Destination()
        {
            // An explicit static constructor, so that the list is read before the first use of this class, and so before
            // CreateClientConfig looks a region up, rather than whenever the runtime chooses.
            KnownRegions = RegionEndpoint.EnumerableAllRegions.Select(endpoint => endpoint.SystemName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        readonly IAmazonS3 client;
        readonly string bucket;
        readonly string prefix;
        readonly TimeProvider timeProvider;

        /// <summary>
        /// Initializes a new instance of the <see cref="S3Destination"/> class.
        /// </summary>
        /// <param name="client">The S3 client: a <see cref="PublisherS3Client"/> configured by <see cref="CreateClientConfig"/>.</param>
        /// <param name="bucket">The bucket's name.</param>
        /// <param name="prefix">The prefix the root is under; none for the bucket's root.</param>
        /// <param name="timeProvider">The clock, for the wait before a 409 is retried.</param>
        public S3Destination(IAmazonS3 client, string bucket, string? prefix, TimeProvider timeProvider)
        {
            this.client = client;
            this.bucket = bucket;
            this.prefix = DestinationPaths.NormalizePrefix(prefix);
            this.timeProvider = timeProvider;
        }

        /// <inheritdoc/>
        public string Description => prefix.Length == 0 ? $"S3 bucket {bucket}" : $"S3 bucket {bucket}, prefix {prefix}/";

        /// <summary>
        /// The client, for the test that checks the factory builds a <see cref="PublisherS3Client"/>.
        /// </summary>
        internal IAmazonS3 Client => client;

        /// <summary>
        /// The client's settings: the bucket's region, the SDK's standard retries (3 attempts, through the generic policy
        /// <see cref="PublisherS3Client"/> installs) and <see cref="RequestTimeout"/>. Tests pass an
        /// <see cref="HttpClientFactory"/> that answers in memory.
        /// </summary>
        public static AmazonS3Config CreateClientConfig(string region, HttpClientFactory? httpClientFactory = null)
        {
            var config = new AmazonS3Config
            {
                RegionEndpoint = RegionEndpoint.GetBySystemName(region),
                RetryMode = RequestRetryMode.Standard,
                MaxErrorRetry = 2,
                Timeout = RequestTimeout,
            };
            if (httpClientFactory != null)
            {
                config.HttpClientFactory = httpClientFactory;
            }
            return config;
        }

        /// <inheritdoc/>
        public async Task ProbeAsync(CancellationToken cancellationToken)
        {
            var controlPrefix = Key(DestinationPaths.ControlFolder + "/");
            try
            {
                await client.ListObjectsV2Async(new ListObjectsV2Request { BucketName = bucket, Prefix = controlPrefix, MaxKeys = 1 }, cancellationToken);
            }
            catch (Exception exception) when (IsStoreFailure(exception, cancellationToken) && IsUnresolvedHostName(exception))
            {
                // No answer from S3 at all: its endpoint's host name doesn't resolve. That is what a region name AWS doesn't
                // have gives, since its endpoint doesn't exist, so at the probe it needs the operator. Once running, the
                // probe has shown the endpoint exists, and the same failure is the network's or DNS's passing one (Failed).
                var region = client.Config.RegionEndpoint?.SystemName;
                throw new DestinationException($"Listing s3://{bucket}/{controlPrefix} failed: {exception.GetType().Name}: {exception.Message} The host name of S3's endpoint for the region '{region}' couldn't be resolved: check that PublisherSettings:Destination:S3:Region names the bucket's AWS region, such as us-east-1, and that this machine can resolve AWS host names.", isPermanent: true, exception);
            }
            catch (Exception exception) when (IsStoreFailure(exception, cancellationToken))
            {
                throw Failed("Listing", controlPrefix, exception);
            }
        }

        /// <summary>
        /// Whether a request got no answer because its host name couldn't be resolved: .NET's name resolution error, or the
        /// socket's "host not found", in the exception or one it wraps.
        /// </summary>
        internal static bool IsUnresolvedHostName(Exception exception)
        {
            for (var current = exception; current != null; current = current.InnerException)
            {
                if (current is HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } or SocketException { SocketErrorCode: SocketError.HostNotFound })
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Whether <paramref name="region"/> is the system name of a region this build's AWS SDK knows, in any case.
        /// </summary>
        internal static bool IsKnownRegion(string region) => KnownRegions.Contains(region);

        /// <inheritdoc/>
        public async Task<MarkerState?> ReadMarkerAsync(CancellationToken cancellationToken)
        {
            var key = Key(DestinationPaths.MarkerPath);
            if (await IsListedAsync(key, cancellationToken) == false)
            {
                return null;
            }
            try
            {
                using var response = await client.GetObjectAsync(new GetObjectRequest { BucketName = bucket, Key = key }, cancellationToken);
                using var content = new MemoryStream();
                await response.ResponseStream.CopyToAsync(content, cancellationToken);
                return new MarkerState(content.ToArray(), response.ETag);
            }
            catch (AmazonS3Exception exception) when (exception.StatusCode == HttpStatusCode.NotFound && exception.ErrorCode == "NoSuchKey")
            {
                return null;
            }
            catch (Exception exception) when (IsStoreFailure(exception, cancellationToken))
            {
                throw Failed("Reading the marker", key, exception);
            }
        }

        /// <inheritdoc/>
        public Task<string> CreateMarkerAsync(ReadOnlyMemory<byte> content, CancellationToken cancellationToken) => PutMarkerAsync(content, expectedVersion: null, cancellationToken);

        /// <inheritdoc/>
        public Task<string> ReplaceMarkerAsync(ReadOnlyMemory<byte> content, string expectedVersion, CancellationToken cancellationToken) => PutMarkerAsync(content, expectedVersion, cancellationToken);

        /// <inheritdoc/>
        public async Task<DestinationFileState> GetFileAsync(string path, CancellationToken cancellationToken)
        {
            DestinationPaths.ValidateFilePath(path);
            var key = Key(path);
            if (await IsListedAsync(key, cancellationToken) == false)
            {
                return DestinationFileState.Absent;
            }
            return await HeadAsync(key, cancellationToken) ?? DestinationFileState.Absent;
        }

        /// <summary>
        /// Looks the file up: S3 adds an object only once it's complete, and the PutObject that adds it raises the
        /// consumers' events, so there's nothing to raise again.
        /// </summary>
        public Task<DestinationFileState> AnnounceFileAsync(string path, FileChecksums checksums, CancellationToken cancellationToken) => GetFileAsync(path, cancellationToken);

        /// <inheritdoc/>
        public async Task<CreateFileResult> CreateFileIfAbsentAsync(string path, string localFile, FileChecksums checksums, CancellationToken cancellationToken)
        {
            DestinationPaths.ValidateFilePath(path);
            var key = Key(path);
            checksums.CheckSizeOf(localFile);
            var request = new PutObjectRequest
            {
                BucketName = bucket,
                Key = key,
                FilePath = localFile,
                IfNoneMatch = "*",
                ChecksumAlgorithm = S3ChecksumAlgorithm.SHA256,
                ChecksumSHA256 = Convert.ToBase64String(Convert.FromHexString(checksums.Sha256)),
            };
            try
            {
                await client.PutObjectAsync(request, cancellationToken);
                return CreateFileResult.Created;
            }
            catch (AmazonS3Exception exception) when (exception.StatusCode == HttpStatusCode.PreconditionFailed || exception.StatusCode == HttpStatusCode.Conflict)
            {
                // 412: the name exists (an SDK retry may have met this file, committed by the attempt before it). 409: a
                // conflicting operation, which S3 says to retry; the name may or may not exist. Listed first, as every
                // lookup is.
                var existing = await IsListedAsync(key, cancellationToken) ? await HeadAsync(key, cancellationToken) : null;
                if (existing == null)
                {
                    throw new DestinationException($"Publishing s3://{bucket}/{key} failed: S3 answered {(int)exception.StatusCode} {exception.ErrorCode} ({exception.Message}), and the name holds nothing yet; it's retried later.", isPermanent: false, exception);
                }
                return CreateFileResult.AlreadyExists(existing.Checksum);
            }
            catch (AmazonS3Exception exception) when (exception.StatusCode == HttpStatusCode.BadRequest && exception.ErrorCode is "BadDigest" or "XAmzContentChecksumMismatch")
            {
                var now = FileChecksums.Measure(localFile, cancellationToken);
                if (now != checksums)
                {
                    throw new LocalFileChangedException($"S3 refused s3://{bucket}/{key} ({exception.ErrorCode}): the built file {localFile} holds {now.SizeBytes} bytes with SHA-256 {now.Sha256}, not the {checksums.SizeBytes} bytes with SHA-256 {checksums.Sha256} recorded for it; nothing was published.", exception);
                }
                throw new DestinationException($"Publishing s3://{bucket}/{key} failed: S3 answered {exception.ErrorCode}, though the built file still hashes as recorded, so its bytes were damaged on the way; it's retried later.", isPermanent: false, exception);
            }
            catch (Exception exception) when (IsStoreFailure(exception, cancellationToken))
            {
                throw Failed("Publishing", key, exception);
            }
        }

        /// <inheritdoc/>
        public Task<int> DeleteLeftoverTemporaryFilesAsync(CancellationToken cancellationToken) => Task.FromResult(0);

        string Key(string path) => DestinationPaths.Join(prefix, path);

        async Task<string> PutMarkerAsync(ReadOnlyMemory<byte> content, string? expectedVersion, CancellationToken cancellationToken)
        {
            var key = Key(DestinationPaths.MarkerPath);
            var bytes = content.ToArray();
            var sha256 = Convert.ToBase64String(SHA256.HashData(bytes));
            var what = expectedVersion == null ? "Creating the marker" : "Replacing the marker";
            for (var attempt = 1; ; attempt++)
            {
                var request = new PutObjectRequest
                {
                    BucketName = bucket,
                    Key = key,
                    InputStream = new MemoryStream(bytes, writable: false),
                    ContentType = "application/json",
                    ChecksumAlgorithm = S3ChecksumAlgorithm.SHA256,
                    ChecksumSHA256 = sha256,
                };
                if (expectedVersion == null)
                {
                    request.IfNoneMatch = "*";
                }
                else
                {
                    request.IfMatch = expectedVersion;
                }
                try
                {
                    var response = await client.PutObjectAsync(request, cancellationToken);
                    return response.ETag;
                }
                catch (AmazonS3Exception exception) when (exception.StatusCode == HttpStatusCode.Conflict && attempt == 1)
                {
                    // A conflicting operation in flight: retried once, then taken as a failed condition.
                    await Task.Delay(ConflictRetryDelay, timeProvider, cancellationToken);
                }
                catch (AmazonS3Exception exception) when (exception.StatusCode == HttpStatusCode.PreconditionFailed || exception.StatusCode == HttpStatusCode.Conflict)
                {
                    throw new MarkerConflictException(expectedVersion == null
                        ? $"The marker s3://{bucket}/{key} exists already (S3 answered {(int)exception.StatusCode} {exception.ErrorCode}), so it wasn't created."
                        : $"The marker s3://{bucket}/{key} isn't at version {expectedVersion} (S3 answered {(int)exception.StatusCode} {exception.ErrorCode}), so it wasn't replaced.", exception);
                }
                catch (AmazonS3Exception exception) when (expectedVersion != null && exception.StatusCode == HttpStatusCode.NotFound && exception.ErrorCode != "NoSuchBucket")
                {
                    throw new MarkerConflictException($"The marker s3://{bucket}/{key} doesn't exist (S3 answered 404 {exception.ErrorCode}), so it can't be replaced from version {expectedVersion}.", exception);
                }
                catch (Exception exception) when (IsStoreFailure(exception, cancellationToken))
                {
                    throw Failed(what, key, exception);
                }
            }
        }

        /// <summary>
        /// Whether <paramref name="key"/> itself is listed: ListObjectsV2 with the key as the prefix, one key. Keys come
        /// in lexicographic order and a key sorts before every longer key it begins, so the key, when present, is first.
        /// </summary>
        async Task<bool> IsListedAsync(string key, CancellationToken cancellationToken)
        {
            try
            {
                var response = await client.ListObjectsV2Async(new ListObjectsV2Request { BucketName = bucket, Prefix = key, MaxKeys = 1 }, cancellationToken);
                return response.S3Objects is { Count: > 0 } objects && objects[0].Key == key;
            }
            catch (Exception exception) when (IsStoreFailure(exception, cancellationToken))
            {
                throw Failed("Listing", key, exception);
            }
        }

        /// <summary>
        /// HeadObject with checksum mode on: the object's state, or null when there's none. A checksum that isn't a whole
        /// object's SHA-256 (a multipart upload's composite one) counts as none.
        /// </summary>
        async Task<DestinationFileState?> HeadAsync(string key, CancellationToken cancellationToken)
        {
            try
            {
                var head = await client.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = bucket, Key = key, ChecksumMode = ChecksumMode.ENABLED }, cancellationToken);
                var buffer = new byte[32];
                var checksum = head.ChecksumSHA256 is { } value && Convert.TryFromBase64String(value, buffer, out var written) && written == 32
                    ? StoredChecksum.FromBytes(ChecksumAlgorithm.Sha256, buffer)
                    : null;
                return DestinationFileState.Complete(checksum, head.ContentLength);
            }
            catch (AmazonS3Exception exception) when (exception.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
            catch (Exception exception) when (IsStoreFailure(exception, cancellationToken))
            {
                throw Failed("Looking up", key, exception);
            }
        }

        DestinationException Failed(string what, string key, Exception exception)
        {
            var where = $"s3://{bucket}/{key}";
            if (exception is AmazonServiceException service)
            {
                var hint = service.StatusCode switch
                {
                    HttpStatusCode.Forbidden => PermissionsHint,
                    HttpStatusCode.MovedPermanently => RegionHint,
                    HttpStatusCode.BadRequest when service.ErrorCode is "AuthorizationHeaderMalformed" or "IllegalLocationConstraintException" => RegionHint,
                    HttpStatusCode.NotFound when service.ErrorCode == "NoSuchBucket" => $" The bucket {bucket} doesn't exist in this account and region.",
                    _ => string.Empty
                };
                return new DestinationException($"{what} {where} failed: S3 answered {(int)service.StatusCode} {service.ErrorCode}: {service.Message}{hint}", IsPermanent(service), exception);
            }
            if (exception is AmazonClientException && exception.Message.StartsWith(UnresolvedCredentialsMessage, StringComparison.Ordinal))
            {
                // No credentials needs the operator, as a refused one does.
                return new DestinationException($"{what} {where} failed: {exception.GetType().Name}: {exception.Message}{NoCredentialsHint}", isPermanent: true, exception);
            }
            return new DestinationException($"{what} {where} failed: {exception.GetType().Name}: {exception.Message}", isPermanent: false, exception);
        }

        /// <summary>
        /// Whether S3's answer needs the operator: access denied, a missing bucket, a wrong region, a request S3 won't
        /// take. Throttling, server errors, timeouts and conflicts pass on their own.
        /// </summary>
        static bool IsPermanent(AmazonServiceException exception)
        {
            var status = (int)exception.StatusCode;
            if (status >= 500 || status == 408 || status == 409 || status == 429 || exception.ErrorCode is "RequestTimeout" or "SlowDown")
            {
                return false;
            }
            return true;
        }

        /// <summary>
        /// Whether an exception is the store's or the network's, as opposed to the caller's cancellation or a bug.
        /// </summary>
        static bool IsStoreFailure(Exception exception, CancellationToken cancellationToken) => exception switch
        {
            OperationCanceledException when cancellationToken.IsCancellationRequested => false,
            AmazonServiceException or AmazonClientException or HttpRequestException or IOException or SocketException or TimeoutException or OperationCanceledException => true,
            _ => false
        };
    }
}
