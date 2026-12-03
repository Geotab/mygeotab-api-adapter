using Amazon.Runtime;
using Amazon.S3;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// One request the fake received, as the store saw it.
    /// </summary>
    /// <param name="Method">The HTTP method.</param>
    /// <param name="Key">The object's key; empty for a request on the bucket.</param>
    /// <param name="Query">The query's parameters.</param>
    /// <param name="Headers">The request's and its content's headers, by case-insensitive name.</param>
    sealed record FakeS3Request(string Method, string Key, IReadOnlyDictionary<string, string> Query, IReadOnlyDictionary<string, string> Headers)
    {
        public string Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;
    }

    /// <summary>
    /// A fault the fake injects into one request.
    /// </summary>
    sealed record FakeS3Fault(FakeS3FaultKind Kind, HttpStatusCode Status = default, string Code = null, string Region = null)
    {
        /// <summary>The request is answered with this status and error code, and not applied.</summary>
        public static FakeS3Fault Answer(HttpStatusCode status, string code) => new(FakeS3FaultKind.Answer, status, code);

        /// <summary>
        /// The request is answered with this status and error code, naming the bucket's region as S3 does for a request
        /// signed for the wrong one (a <c>Region</c> element in the error), and not applied.
        /// </summary>
        public static FakeS3Fault AnswerNamingRegion(HttpStatusCode status, string code, string region) => new(FakeS3FaultKind.Answer, status, code, region);

        /// <summary>The connection drops before the store applies the request.</summary>
        public static FakeS3Fault DropBeforeApplying { get; } = new(FakeS3FaultKind.DropBeforeApplying);

        /// <summary>The store applies the request, then the connection drops before the response: the ambiguous commit.</summary>
        public static FakeS3Fault DropAfterApplying { get; } = new(FakeS3FaultKind.DropAfterApplying);

        /// <summary>No answer comes: thrown as HttpClient throws at its timeout.</summary>
        public static FakeS3Fault TimeOut { get; } = new(FakeS3FaultKind.TimeOut);
    }

    enum FakeS3FaultKind
    {
        Answer,
        DropBeforeApplying,
        DropAfterApplying,
        TimeOut
    }

    /// <summary>
    /// An in-memory S3 bucket behind the real SDK client: an <see cref="HttpMessageHandler"/> answering PutObject,
    /// HeadObject, GetObject and ListObjectsV2 by S3's documented rules, each cited where it's applied, with what the
    /// pages leave open marked as such. Pages are under
    /// https://docs.aws.amazon.com/AmazonS3/latest/. Requests are applied one at a time, so a condition and its write are
    /// atomic. It doesn't check signatures. A request it doesn't implement gets 501, so a test fails loudly. The
    /// <see cref="NetworkGuard"/> stops the region lookup the SDK's stock client sends past it after a 400.
    /// </summary>
    sealed class FakeS3 : HttpMessageHandler
    {
        const string AccessKey = "AKIDEXAMPLE";
        const string SecretKey = "fake-secret-never-logged";
        const int MinimumChunkBytes = 8192;
        static readonly DateTimeOffset LastModified = new(2026, 10, 21, 17, 0, 0, TimeSpan.Zero);

        readonly object gate = new();
        readonly SortedDictionary<string, StoredObject> objects = new(StringComparer.Ordinal);
        readonly List<FakeS3Request> requests = [];
        readonly List<(FakeS3Fault Fault, Func<FakeS3Request, bool> Matches)> faults = [];
        readonly List<string> replaced = [];
        readonly List<string> deleted = [];

        public FakeS3(string bucket, string region = "us-east-1")
        {
            Bucket = bucket;
            Region = region;
        }

        public string Bucket { get; }

        /// <summary>The bucket's region; a request addressed to another region gets 301 PermanentRedirect.</summary>
        public string Region { get; }

        public bool BucketExists { get; set; } = true;

        /// <summary>Whether the caller holds <c>s3:ListBucket</c>.</summary>
        public bool CanList { get; set; } = true;

        /// <summary>
        /// Whether S3 counts the caller's <c>s3:ListBucket</c> grant when a HEAD or GET names a missing key. When false, it
        /// answers 403 while listing still works, as S3 may under a grant conditioned on the prefix.
        /// </summary>
        public bool MissingKeyCountsListGrant { get; set; } = true;

        /// <summary>Whether the caller holds <c>s3:GetObject</c>.</summary>
        public bool CanRead { get; set; } = true;

        /// <summary>Whether the caller holds <c>s3:PutObject</c>.</summary>
        public bool CanWrite { get; set; } = true;

        /// <summary>
        /// The code a checksum that doesn't match the data is answered with: BadDigest, which the user guide names, or
        /// XAmzContentChecksumMismatch, which field reports show.
        /// </summary>
        public string ChecksumMismatchCode { get; set; } = "BadDigest";

        public IReadOnlyList<FakeS3Request> Requests
        {
            get
            {
                lock (gate)
                {
                    return requests.ToList();
                }
            }
        }

        /// <summary>The keys a PUT replaced.</summary>
        public IReadOnlyList<string> Replaced
        {
            get
            {
                lock (gate)
                {
                    return replaced.ToList();
                }
            }
        }

        /// <summary>The keys a DELETE named.</summary>
        public IReadOnlyList<string> Deleted
        {
            get
            {
                lock (gate)
                {
                    return deleted.ToList();
                }
            }
        }

        /// <summary>
        /// The publisher's own client for this bucket, with its settings, its transport this fake.
        /// </summary>
        public PublisherS3Client Client(string region = null) => new(new BasicAWSCredentials(AccessKey, SecretKey), S3Destination.CreateClientConfig(region ?? Region, new FakeS3HttpClientFactory(this)));

        /// <summary>
        /// The SDK's stock client with the publisher's settings, its transport this fake: the client whose S3 retry policy
        /// looks the bucket's region up past the transport after a 400, which <see cref="PublisherS3Client"/> replaces.
        /// </summary>
        public AmazonS3Client StockClient() => new(new BasicAWSCredentials(AccessKey, SecretKey), S3Destination.CreateClientConfig(Region, new FakeS3HttpClientFactory(this)));

        /// <summary>
        /// Injects <paramref name="fault"/> into the next request <paramref name="matches"/> picks (any request when
        /// null).
        /// </summary>
        public void Inject(FakeS3Fault fault, Func<FakeS3Request, bool> matches = null)
        {
            lock (gate)
            {
                faults.Add((fault, matches ?? (_ => true)));
            }
        }

        public void ClearRequests()
        {
            lock (gate)
            {
                requests.Clear();
            }
        }

        /// <summary>
        /// Puts an object straight into the bucket, as another writer would, with or without a SHA-256.
        /// </summary>
        public void Seed(string key, byte[] content, bool withSha256 = true)
        {
            lock (gate)
            {
                objects[key] = new StoredObject(content, Md5ETag(content), withSha256 ? Convert.ToBase64String(SHA256.HashData(content)) : null, "application/octet-stream");
            }
        }

        public byte[] ContentOf(string key)
        {
            lock (gate)
            {
                return objects.TryGetValue(key, out var stored) ? stored.Content : null;
            }
        }

        public IReadOnlyList<string> Keys
        {
            get
            {
                lock (gate)
                {
                    return objects.Keys.ToList();
                }
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in request.Headers.Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>()))
            {
                headers[header.Key] = string.Join(",", header.Value);
            }
            var uri = request.RequestUri;
            var (bucket, key, hostRegion) = Address(uri);
            var query = ParseQuery(uri.Query);
            var received = new FakeS3Request(request.Method.Method, key, query, headers);
            FakeS3Fault fault;
            lock (gate)
            {
                requests.Add(received);
                var index = faults.FindIndex(entry => entry.Matches(received));
                fault = index < 0 ? null : faults[index].Fault;
                if (index >= 0)
                {
                    faults.RemoveAt(index);
                }
            }
            var isHead = request.Method == HttpMethod.Head;
            switch (fault?.Kind)
            {
                case FakeS3FaultKind.Answer:
                    return Error(fault.Status, fault.Code, "Injected by the test.", isHead, fault.Region);
                case FakeS3FaultKind.DropBeforeApplying:
                    throw Dropped();
                case FakeS3FaultKind.TimeOut:
                    throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 1800 seconds elapsing.", new TimeoutException("The operation was canceled."));
            }
            HttpResponseMessage response;
            lock (gate)
            {
                response = Apply(received, bucket, hostRegion, body, isHead);
            }
            if (fault?.Kind == FakeS3FaultKind.DropAfterApplying)
            {
                response.Dispose();
                throw Dropped();
            }
            return response;
        }

        HttpResponseMessage Apply(FakeS3Request request, string bucket, string hostRegion, byte[] body, bool isHead)
        {
            if (hostRegion != Region)
            {
                // A bucket addressed through another region's endpoint: 301 PermanentRedirect (API/API_Error.html).
                var redirect = Error(HttpStatusCode.MovedPermanently, "PermanentRedirect", "The bucket you are attempting to access must be addressed using the specified endpoint. Please send all future requests to this endpoint.", isHead);
                redirect.Headers.TryAddWithoutValidation("x-amz-bucket-region", Region);
                return redirect;
            }
            if (bucket != Bucket || BucketExists == false)
            {
                // API/API_Error.html, API/API_ListObjectsV2.html: 404 NoSuchBucket.
                return Error(HttpStatusCode.NotFound, "NoSuchBucket", "The specified bucket does not exist", isHead);
            }
            return (request.Method, request.Key.Length == 0) switch
            {
                ("GET", true) when request.Query.ContainsKey("list-type") => List(request),
                ("PUT", false) => Put(request, body),
                ("HEAD", false) => Get(request, withBody: false),
                ("GET", false) when request.Query.Count == 0 => Get(request, withBody: true),
                ("DELETE", false) => Delete(request),
                _ => NotImplemented(request, isHead)
            };
        }

        HttpResponseMessage Put(FakeS3Request request, byte[] body)
        {
            if (request.Query.Count > 0)
            {
                return NotImplemented(request, isHead: false);
            }
            if (CanWrite == false)
            {
                return Error(HttpStatusCode.Forbidden, "AccessDenied", "Access Denied", isHead: false);
            }
            byte[] data;
            Dictionary<string, string> trailers;
            var contentSha256 = request.Header("x-amz-content-sha256") ?? string.Empty;
            if (contentSha256.StartsWith("STREAMING-", StringComparison.Ordinal) || (request.Header("Content-Encoding") ?? string.Empty).Contains("aws-chunked", StringComparison.Ordinal))
            {
                // userguide/checking-object-integrity-upload.html, "Using trailing checksums": the aws-chunked body.
                var problem = DecodeChunked(body, out data, out trailers);
                if (problem != null)
                {
                    return Error(HttpStatusCode.BadRequest, "IncompleteBody", $"The aws-chunked body is malformed: {problem}.", isHead: false);
                }
                if (long.TryParse(request.Header("x-amz-decoded-content-length"), NumberStyles.None, CultureInfo.InvariantCulture, out var decodedLength) == false || decodedLength != data.Length)
                {
                    return Error(HttpStatusCode.BadRequest, "IncompleteBody", $"x-amz-decoded-content-length says {request.Header("x-amz-decoded-content-length")}, the body holds {data.Length} bytes.", isHead: false);
                }
            }
            else
            {
                data = body;
                trailers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }
            var checksumHeaders = request.Headers.Keys.Concat(trailers.Keys).Where(name => name.StartsWith("x-amz-checksum-", StringComparison.OrdinalIgnoreCase) && name.Equals("x-amz-checksum-type", StringComparison.OrdinalIgnoreCase) == false).ToList();
            if (checksumHeaders.Any(name => name.Equals("x-amz-checksum-sha256", StringComparison.OrdinalIgnoreCase) == false))
            {
                // The publisher sends SHA-256 only; anything else is outside what the fake implements.
                return NotImplemented(request, isHead: false);
            }
            var sha256 = request.Header("x-amz-checksum-sha256") ?? (trailers.TryGetValue("x-amz-checksum-sha256", out var trailed) ? trailed : null);
            var actualSha256 = Convert.ToBase64String(SHA256.HashData(data));
            if (sha256 != null && sha256 != actualSha256)
            {
                // userguide/checking-object-integrity-upload.html: S3 calculates the checksum itself; "If the values
                // don't match, the request is rejected."
                return Error(HttpStatusCode.BadRequest, ChecksumMismatchCode, "The SHA256 you specified did not match the calculated checksum.", isHead: false);
            }
            var ifNoneMatch = request.Header("If-None-Match");
            var ifMatch = request.Header("If-Match");
            if (ifNoneMatch != null && ifMatch != null)
            {
                return NotImplemented(request, isHead: false);
            }
            objects.TryGetValue(request.Key, out var existing);
            if (ifNoneMatch != null)
            {
                if (ifNoneMatch != "*")
                {
                    return NotImplemented(request, isHead: false);
                }
                if (existing != null)
                {
                    // API/API_PutObject.html: "Otherwise, Amazon S3 returns a 412 Precondition Failed error." Of
                    // concurrent conditional writes the first to finish wins (userguide/conditional-writes.html).
                    return Error(HttpStatusCode.PreconditionFailed, "PreconditionFailed", "At least one of the pre-conditions you specified did not hold", isHead: false);
                }
            }
            if (ifMatch != null)
            {
                if (existing == null)
                {
                    // userguide/conditional-writes.html: no current object version fails with 404 Not Found (its code
                    // isn't documented; NoSuchKey is the generic one).
                    return Error(HttpStatusCode.NotFound, "NoSuchKey", "The specified key does not exist.", isHead: false);
                }
                if (ifMatch != existing.ETag)
                {
                    // API/API_PutObject.html: "If the ETag values do not match, the operation returns a 412."
                    return Error(HttpStatusCode.PreconditionFailed, "PreconditionFailed", "At least one of the pre-conditions you specified did not hold", isHead: false);
                }
            }
            if (existing != null)
            {
                replaced.Add(request.Key);
            }
            // userguide/Welcome.html#ConsistencyModel: atomic, never partial, read-after-write consistent.
            var stored = new StoredObject(data, Md5ETag(data), sha256, request.Header("Content-Type") ?? "application/octet-stream");
            objects[request.Key] = stored;
            var response = Respond(HttpStatusCode.OK, []);
            response.Headers.TryAddWithoutValidation("ETag", stored.ETag);
            if (sha256 != null)
            {
                response.Headers.TryAddWithoutValidation("x-amz-checksum-sha256", sha256);
                // API/API_PutObject.html: "For PutObject uploads, the checksum type is always FULL_OBJECT."
                response.Headers.TryAddWithoutValidation("x-amz-checksum-type", "FULL_OBJECT");
            }
            return response;
        }

        HttpResponseMessage Get(FakeS3Request request, bool withBody)
        {
            var isHead = withBody == false;
            if (CanRead == false)
            {
                return Error(HttpStatusCode.Forbidden, "AccessDenied", "Access Denied", isHead);
            }
            if (objects.TryGetValue(request.Key, out var stored) == false)
            {
                // API/API_HeadObject.html, API/API_GetObject.html: 404 with s3:ListBucket, 403 without; a HEAD error
                // has no body.
                return CanList && MissingKeyCountsListGrant
                    ? Error(HttpStatusCode.NotFound, "NoSuchKey", "The specified key does not exist.", isHead)
                    : Error(HttpStatusCode.Forbidden, "AccessDenied", "Access Denied", isHead);
            }
            var response = Respond(HttpStatusCode.OK, withBody ? stored.Content : []);
            response.Content.Headers.ContentLength = stored.Content.Length;
            response.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(stored.ContentType);
            response.Content.Headers.LastModified = LastModified;
            response.Headers.TryAddWithoutValidation("ETag", stored.ETag);
            // API/API_HeadObject.html: the checksum comes back only with checksum mode ENABLED, and only when one was
            // uploaded with the object.
            if (string.Equals(request.Header("x-amz-checksum-mode"), "ENABLED", StringComparison.Ordinal) && stored.Sha256 != null)
            {
                response.Headers.TryAddWithoutValidation("x-amz-checksum-sha256", stored.Sha256);
                response.Headers.TryAddWithoutValidation("x-amz-checksum-type", "FULL_OBJECT");
            }
            return response;
        }

        HttpResponseMessage List(FakeS3Request request)
        {
            var known = new HashSet<string>(["list-type", "prefix", "max-keys", "continuation-token", "start-after"]);
            if (request.Query["list-type"] != "2" || request.Query.Keys.Any(name => known.Contains(name) == false))
            {
                return NotImplemented(request, isHead: false);
            }
            if (CanList == false)
            {
                return Error(HttpStatusCode.Forbidden, "AccessDenied", "Access Denied", isHead: false);
            }
            var prefix = request.Query.GetValueOrDefault("prefix", string.Empty);
            var maxKeys = request.Query.TryGetValue("max-keys", out var max) ? int.Parse(max, CultureInfo.InvariantCulture) : 1000;
            var after = request.Query.GetValueOrDefault("continuation-token") ?? request.Query.GetValueOrDefault("start-after") ?? string.Empty;
            // API/API_ListObjectsV2.html: keys in lexicographic order, up to max-keys, a continuation token when truncated.
            var matching = objects.Where(entry => entry.Key.StartsWith(prefix, StringComparison.Ordinal) && string.CompareOrdinal(entry.Key, after) > 0).ToList();
            var page = matching.Take(maxKeys).ToList();
            var truncated = matching.Count > page.Count;
            var xml = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<ListBucketResult xmlns=\"http://s3.amazonaws.com/doc/2006-03-01/\">");
            xml.Append($"<Name>{SecurityElement.Escape(Bucket)}</Name><Prefix>{SecurityElement.Escape(prefix)}</Prefix><KeyCount>{page.Count}</KeyCount><MaxKeys>{maxKeys}</MaxKeys><IsTruncated>{(truncated ? "true" : "false")}</IsTruncated>");
            foreach (var (key, stored) in page)
            {
                xml.Append($"<Contents><Key>{SecurityElement.Escape(key)}</Key><LastModified>{LastModified:yyyy-MM-ddTHH:mm:ss.fffZ}</LastModified><ETag>{SecurityElement.Escape(stored.ETag)}</ETag><Size>{stored.Content.Length}</Size><StorageClass>STANDARD</StorageClass></Contents>");
            }
            if (truncated)
            {
                xml.Append($"<NextContinuationToken>{SecurityElement.Escape(page[^1].Key)}</NextContinuationToken>");
            }
            xml.Append("</ListBucketResult>");
            var response = Respond(HttpStatusCode.OK, Encoding.UTF8.GetBytes(xml.ToString()));
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/xml");
            return response;
        }

        HttpResponseMessage Delete(FakeS3Request request)
        {
            // The publisher never deletes; one recorded here fails the contract suite's mutation check.
            deleted.Add(request.Key);
            return NotImplemented(request, isHead: false);
        }

        /// <summary>
        /// Decodes an aws-chunked body: <c>&lt;hex size&gt;;chunk-signature=&lt;sig&gt;\r\n&lt;bytes&gt;\r\n</c> per
        /// chunk, ending with a zero-length chunk, then any trailers and a final CRLF. Every chunk but the last holds at
        /// least 8 KiB. Returns the problem, or null.
        /// </summary>
        static string DecodeChunked(byte[] body, out byte[] data, out Dictionary<string, string> trailers)
        {
            data = [];
            trailers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using var decoded = new MemoryStream();
            var sizes = new List<int>();
            var position = 0;
            while (true)
            {
                var lineEnd = IndexOfCrLf(body, position);
                if (lineEnd < 0)
                {
                    return "a chunk header without its CRLF";
                }
                var header = Encoding.ASCII.GetString(body, position, lineEnd - position);
                var parts = header.Split(';');
                if (int.TryParse(parts[0], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var size) == false || size < 0 || parts.Skip(1).Any(part => part.StartsWith("chunk-signature=", StringComparison.Ordinal) == false))
                {
                    return $"the chunk header '{header}'";
                }
                position = lineEnd + 2;
                if (size == 0)
                {
                    break;
                }
                if (position + size + 2 > body.Length || body[position + size] != '\r' || body[position + size + 1] != '\n')
                {
                    return "a chunk shorter than its size";
                }
                decoded.Write(body, position, size);
                sizes.Add(size);
                position += size + 2;
            }
            if (sizes.Count > 1 && sizes.Take(sizes.Count - 1).Any(size => size < MinimumChunkBytes))
            {
                return "a chunk before the last under 8 KiB";
            }
            var rest = Encoding.ASCII.GetString(body, position, body.Length - position);
            if (rest.EndsWith("\r\n", StringComparison.Ordinal) == false)
            {
                return "no final CRLF";
            }
            foreach (var line in rest[..^2].Split('\n').Select(line => line.TrimEnd('\r')).Where(line => line.Length > 0))
            {
                var colon = line.IndexOf(':');
                if (colon <= 0)
                {
                    return $"the trailer '{line}'";
                }
                trailers[line[..colon]] = line[(colon + 1)..];
            }
            data = decoded.ToArray();
            return null;
        }

        static int IndexOfCrLf(byte[] bytes, int start)
        {
            for (var i = start; i + 1 < bytes.Length; i++)
            {
                if (bytes[i] == '\r' && bytes[i + 1] == '\n')
                {
                    return i;
                }
            }
            return -1;
        }

        /// <summary>
        /// The bucket, the key and the region a request is addressed to: virtual-hosted
        /// (<c>https://&lt;bucket&gt;.s3.&lt;region&gt;.amazonaws.com/&lt;key&gt;</c>, the SDK's default) or path-style.
        /// </summary>
        static (string Bucket, string Key, string Region) Address(Uri uri)
        {
            var host = uri.Host;
            var path = Uri.UnescapeDataString(uri.AbsolutePath);
            var marker = host.IndexOf(".s3.", StringComparison.Ordinal);
            if (marker > 0)
            {
                return (host[..marker], path.TrimStart('/'), RegionOf(host[(marker + 1)..]));
            }
            var segments = path.TrimStart('/').Split('/', 2);
            return (segments[0], segments.Length > 1 ? segments[1] : string.Empty, RegionOf(host));
        }

        static string RegionOf(string serviceHost)
        {
            // s3.<region>.amazonaws.com; the legacy global endpoint s3.amazonaws.com is us-east-1.
            var labels = serviceHost.Split('.');
            return labels.Length >= 4 && labels[0] == "s3" ? labels[1] : "us-east-1";
        }

        static Dictionary<string, string> ParseQuery(string query)
        {
            var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var equals = pair.IndexOf('=');
                var name = Uri.UnescapeDataString(equals < 0 ? pair : pair[..equals]);
                parameters[name] = equals < 0 ? string.Empty : Uri.UnescapeDataString(pair[(equals + 1)..]);
            }
            return parameters;
        }

        static string Md5ETag(byte[] content) => $"\"{Convert.ToHexStringLower(MD5.HashData(content))}\"";

        static HttpRequestException Dropped() => new("An error occurred while sending the request.", new IOException("Unable to read data from the transport connection: An existing connection was forcibly closed by the remote host."));

        static HttpResponseMessage Respond(HttpStatusCode status, byte[] body)
        {
            var response = new HttpResponseMessage(status) { Content = new ByteArrayContent(body) };
            response.Headers.TryAddWithoutValidation("x-amz-request-id", "FAKES3REQUEST");
            return response;
        }

        /// <summary>
        /// An error in S3's form: <c>&lt;Error&gt;&lt;Code/&gt;&lt;Message/&gt;&lt;/Error&gt;</c>, or no body for a HEAD
        /// (API/API_Error.html; API/API_HeadObject.html).
        /// </summary>
        static HttpResponseMessage Error(HttpStatusCode status, string code, string message, bool isHead, string region = null)
        {
            if (isHead)
            {
                return Respond(status, []);
            }
            var regionElement = region == null ? string.Empty : $"<Region>{SecurityElement.Escape(region)}</Region>";
            var xml = $"<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<Error><Code>{SecurityElement.Escape(code)}</Code><Message>{SecurityElement.Escape(message)}</Message>{regionElement}<RequestId>FAKES3REQUEST</RequestId><HostId>FAKES3HOST</HostId></Error>";
            var response = Respond(status, Encoding.UTF8.GetBytes(xml));
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/xml");
            return response;
        }

        static HttpResponseMessage NotImplemented(FakeS3Request request, bool isHead) => Error(HttpStatusCode.NotImplemented, "NotImplemented", $"The fake doesn't implement {request.Method} '{request.Key}' with query '{string.Join("&", request.Query.Keys)}'.", isHead);

        sealed record StoredObject(byte[] Content, string ETag, string Sha256, string ContentType);
    }

    /// <summary>
    /// Hands the SDK client an <see cref="HttpClient"/> over the fake, so every request stays in memory.
    /// </summary>
    sealed class FakeS3HttpClientFactory(HttpMessageHandler handler) : HttpClientFactory
    {
        public override HttpClient CreateHttpClient(IClientConfig clientConfig) => new(handler, disposeHandler: false);

        public override bool UseSDKHttpClientCaching(IClientConfig clientConfig) => false;

        public override bool DisposeHttpClientsAfterUse(IClientConfig clientConfig) => false;
    }
}
