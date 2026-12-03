using Azure.Core;
using Azure.Core.Pipeline;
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
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// One request the ADLS Gen2 fake received.
    /// </summary>
    /// <param name="Endpoint"><c>dfs</c> or <c>blob</c>.</param>
    /// <param name="Method">The HTTP method.</param>
    /// <param name="Path">The path under the file system; empty for a request on the file system.</param>
    /// <param name="Query">The query's parameters.</param>
    /// <param name="Headers">The request's and its content's headers, by case-insensitive name.</param>
    sealed record FakeAdlsRequest(string Endpoint, string Method, string Path, IReadOnlyDictionary<string, string> Query, IReadOnlyDictionary<string, string> Headers)
    {
        public string Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;

        public string Action => Query.TryGetValue("action", out var action) ? action : null;

        /// <summary>A rename: Path - Create with <c>mode</c>.</summary>
        public bool IsRename => Endpoint == "dfs" && Method == "PUT" && Query.ContainsKey("mode");

        /// <summary>A flush that closes the file.</summary>
        public bool IsClose => Action == "flush" && Query.TryGetValue("close", out var close) && close == "true";

        /// <summary>
        /// The endpoint and method, then a create's resource, <c>rename</c>, or the action, with <c>close</c> for a closing
        /// flush: <c>dfs PUT file</c>, <c>dfs PUT rename</c>, <c>dfs PATCH flush close</c>, <c>blob HEAD</c>.
        /// </summary>
        public string Shape => this switch
        {
            { IsClose: true } => $"{Endpoint} {Method} flush close",
            { Action: { } action } => $"{Endpoint} {Method} {action}",
            { IsRename: true } => $"{Endpoint} {Method} rename",
            _ when Query.TryGetValue("resource", out var resource) => $"{Endpoint} {Method} {resource}",
            _ => $"{Endpoint} {Method}"
        };
    }

    /// <summary>
    /// A fault the ADLS Gen2 fake injects into one request.
    /// </summary>
    sealed record FakeAdlsFault(FakeAdlsFaultKind Kind, HttpStatusCode Status = default, string Code = null, Action Step = null, CancellationTokenSource Caller = null)
    {
        /// <summary>
        /// The caller's process ends just before the store applies the request: <paramref name="caller"/>, the source of
        /// the token the caller passed, is canceled and the request never answered, so nothing more is sent.
        /// </summary>
        public static FakeAdlsFault CrashBeforeApplying(CancellationTokenSource caller) => new(FakeAdlsFaultKind.CrashBeforeApplying, Caller: caller);

        /// <summary>
        /// The store applies the request, then the caller's process ends before the response reaches it.
        /// </summary>
        public static FakeAdlsFault CrashAfterApplying(CancellationTokenSource caller) => new(FakeAdlsFaultKind.CrashAfterApplying, Caller: caller);

        /// <summary>The request is answered with this status and error code, and not applied.</summary>
        public static FakeAdlsFault Answer(HttpStatusCode status, string code) => new(FakeAdlsFaultKind.Answer, status, code);

        /// <summary>The connection drops before the store applies the request.</summary>
        public static FakeAdlsFault DropBeforeApplying { get; } = new(FakeAdlsFaultKind.DropBeforeApplying);

        /// <summary>The store applies the request, then the connection drops before the response: the ambiguous commit.</summary>
        public static FakeAdlsFault DropAfterApplying { get; } = new(FakeAdlsFaultKind.DropAfterApplying);

        /// <summary>The request times out unanswered.</summary>
        public static FakeAdlsFault TimeOut { get; } = new(FakeAdlsFaultKind.TimeOut);

        /// <summary>Another writer's <paramref name="step"/> runs just before the store applies the request.</summary>
        public static FakeAdlsFault Before(Action step) => new(FakeAdlsFaultKind.Before, Step: step);
    }

    enum FakeAdlsFaultKind
    {
        Answer,
        DropBeforeApplying,
        DropAfterApplying,
        TimeOut,
        Before,
        CrashBeforeApplying,
        CrashAfterApplying
    }

    /// <summary>
    /// An in-memory ADLS Gen2 file system behind the real SDK clients, over both of its endpoints: the Data Lake API's
    /// create, rename, append, flush, delete and list, and the Blob API's Get Blob Properties, Get Blob and Put Blob, by
    /// the documented rules, each cited where it's applied, with what the pages leave open marked as such. Pages are under
    /// https://learn.microsoft.com/en-us/rest/api/storageservices/ (Data Lake under <c>datalakestoragegen2/path/</c>).
    /// Where the documentation and field reports disagree about a status, the fake answers the field's by default and the
    /// documented one when asked, and the tests run both. Requests are applied one at a time. Each BlobCreated and
    /// BlobRenamed event the service would raise is recorded, and so is every request that wrote content at a name
    /// outside <c>_publisher/</c>, which under the publisher's rules only ever gets a file by a rename. A request it
    /// doesn't implement gets 501, so a test fails loudly.
    /// </summary>
    sealed class FakeAdlsGen2 : HttpMessageHandler
    {
        static readonly DateTimeOffset LastModified = new(2026, 10, 21, 17, 0, 0, TimeSpan.Zero);

        readonly object gate = new();
        readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
        readonly List<FakeAdlsRequest> requests = [];
        readonly List<(FakeAdlsFault Fault, Func<FakeAdlsRequest, bool> Matches)> faults = [];
        readonly List<(string Api, string Path, long ContentLength)> events = [];
        readonly List<string> replaced = [];
        readonly List<string> deleted = [];
        readonly List<string> contentWrites = [];
        readonly List<string> violations = [];
        long etagCounter;

        public FakeAdlsGen2(string account, string fileSystem)
        {
            Account = account;
            FileSystem = fileSystem;
        }

        public string Account { get; }

        public string FileSystem { get; }

        public bool FileSystemExists { get; set; } = true;

        /// <summary>Whether the identity may write (Storage Blob Data Contributor, or write ACLs).</summary>
        public bool CanWrite { get; set; } = true;

        /// <summary>Whether the identity may read.</summary>
        public bool CanRead { get; set; } = true;

        /// <summary>
        /// Answers the documented statuses where they and the field reports disagree: 412 ConditionNotMet for a create
        /// or a Put Blob onto an existing name, and 404 BlobNotFound for <c>If-Match</c> on a missing blob, instead of
        /// 409 PathAlreadyExists, 409 BlobAlreadyExists and 412.
        /// </summary>
        public bool DocumentedStatuses { get; set; }

        /// <summary>Whether the identity may delete (Storage Blob Data Contributor has the right; a custom role may not).</summary>
        public bool CanDelete { get; set; } = true;

        /// <summary>Whether the identity may rename (move) a file.</summary>
        public bool CanRename { get; set; } = true;

        /// <summary>
        /// Whether a rename's 201 carries the file's ETag, as the SDK's recorded traffic shows; the page lists the header
        /// for create and rename alike without saying.
        /// </summary>
        public bool RenameReturnsETag { get; set; } = true;

        /// <summary>
        /// Whether a rename checks its source before its destination's condition, so an SDK retry of a rename that
        /// committed meets 404 SourcePathNotFound rather than the failed condition. The order isn't documented.
        /// </summary>
        public bool RenameChecksSourceFirst { get; set; }

        /// <summary>How many paths one page of a listing holds (the service's most is 5,000).</summary>
        public int ListPageSize { get; set; } = 5000;

        public Uri DfsEndpoint => new($"https://{Account}.dfs.core.windows.net");

        public Uri BlobEndpoint => new($"https://{Account}.blob.core.windows.net");

        public IReadOnlyList<FakeAdlsRequest> Requests
        {
            get
            {
                lock (gate)
                {
                    return requests.ToList();
                }
            }
        }

        /// <summary>
        /// The events the service would raise, BlobCreated, BlobRenamed and BlobDeleted: its <c>data.api</c>, the path
        /// (a rename's destination) and the file's length.
        /// </summary>
        public IReadOnlyList<(string Api, string Path, long ContentLength)> Events
        {
            get
            {
                lock (gate)
                {
                    return events.ToList();
                }
            }
        }

        /// <summary>The paths whose committed content a write or a rename replaced.</summary>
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

        /// <summary>The paths a DELETE removed.</summary>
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
        /// The requests that wrote content at a name outside <c>_publisher/</c>: a file's create, an append, or a flush
        /// that added data. A publish puts files there only by renaming a complete one, so this stays empty.
        /// </summary>
        public IReadOnlyList<string> ContentWritesAtFinalNames
        {
            get
            {
                lock (gate)
                {
                    return contentWrites.ToList();
                }
            }
        }

        /// <summary>
        /// Each moment a name outside <c>_publisher/</c> held a file of the publisher's that wasn't complete: appends
        /// held, nothing committed, or no stored MD5 equal to its content's. Checked after every request is applied;
        /// the files a test seeds, as another writer's, aren't checked.
        /// </summary>
        public IReadOnlyList<string> Violations
        {
            get
            {
                lock (gate)
                {
                    return violations.ToList();
                }
            }
        }

        /// <summary>The files in <c>_publisher/tmp/</c> folders.</summary>
        public IReadOnlyList<string> TemporaryFiles => Files.Where(IsTemporaryPath).ToList();

        static bool IsControlPath(string path) => path.Split('/').Contains("_publisher");

        static bool IsTemporaryPath(string path) => path.StartsWith("_publisher/tmp/", StringComparison.Ordinal) || path.Contains("/_publisher/tmp/", StringComparison.Ordinal);

        /// <summary>
        /// The publisher's destination over this fake: the real SDK clients with their default retry counts, a token
        /// that's never checked unless <paramref name="credential"/> is given, and a 1-millisecond retry delay so the
        /// tests stay fast.
        /// </summary>
        public AdlsGen2Destination Destination(string directory, TokenCredential credential = null) => AdlsGen2Destination.Create(Account, DfsEndpoint, BlobEndpoint, FileSystem, directory, credential ?? new FakeTokenCredential(), new HttpClientTransport(new HttpClient(this, disposeHandler: false)), TimeSpan.FromMilliseconds(1));

        /// <summary>
        /// The ETag the path has now, or null when there's nothing there.
        /// </summary>
        public string ETagOf(string path)
        {
            lock (gate)
            {
                return entries.TryGetValue(path, out var entry) ? entry.ETag : null;
            }
        }

        /// <summary>
        /// Injects <paramref name="fault"/> into the next request <paramref name="matches"/> picks (any request when null).
        /// </summary>
        public void Inject(FakeAdlsFault fault, Func<FakeAdlsRequest, bool> matches = null)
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
        /// Puts a complete file straight into the file system, as another writer would, with or without a Content-MD5,
        /// through the Data Lake API or the Blob API.
        /// </summary>
        public void Seed(string path, byte[] content, bool withMd5 = true, bool byBlobApi = false)
        {
            lock (gate)
            {
                var entry = CreateEntry(path, isDirectory: false);
                entry.Committed = content;
                entry.ContentMd5 = withMd5 ? MD5.HashData(content) : null;
                entry.WrittenByBlobApi = byBlobApi;
                entry.Seeded = true;
            }
        }

        /// <summary>
        /// Puts a directory straight into the file system.
        /// </summary>
        public void SeedDirectory(string path)
        {
            lock (gate)
            {
                CreateEntry(path, isDirectory: true);
            }
        }

        /// <summary>
        /// Leaves a file as another writer's crash between its create and its flush would: created, empty, with appends
        /// held or not.
        /// </summary>
        public void SeedCreatedOnly(string path, params (long Position, byte[] Data)[] heldAppends)
        {
            lock (gate)
            {
                var entry = CreateEntry(path, isDirectory: false);
                entry.Seeded = true;
                foreach (var (position, data) in heldAppends)
                {
                    entry.Held[position] = data;
                }
            }
        }

        public byte[] ContentOf(string path)
        {
            lock (gate)
            {
                return entries.TryGetValue(path, out var entry) && entry.IsDirectory == false ? entry.Committed : null;
            }
        }

        /// <summary>
        /// Takes a file away, as another process deleting it would.
        /// </summary>
        public void Remove(string path)
        {
            lock (gate)
            {
                entries.Remove(path);
            }
        }

        /// <summary>The files there, created or complete.</summary>
        public IReadOnlyList<string> Files
        {
            get
            {
                lock (gate)
                {
                    return entries.Where(entry => entry.Value.IsDirectory == false).Select(entry => entry.Key).OrderBy(path => path, StringComparer.Ordinal).ToList();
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
            var endpoint = uri.Host == DfsEndpoint.Host ? "dfs" : uri.Host == BlobEndpoint.Host ? "blob" : "other";
            var segments = Uri.UnescapeDataString(uri.AbsolutePath).TrimStart('/').Split('/', 2);
            var fileSystem = segments[0];
            var path = segments.Length > 1 ? segments[1].TrimEnd('/') : string.Empty;
            var received = new FakeAdlsRequest(endpoint, request.Method.Method, path, ParseQuery(uri.Query), headers);
            var isHead = request.Method == HttpMethod.Head;
            FakeAdlsFault fault;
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
            switch (fault?.Kind)
            {
                case FakeAdlsFaultKind.Answer:
                    return Echo(Error(endpoint, fault.Status, fault.Code, "Injected by the test.", isHead), received);
                case FakeAdlsFaultKind.DropBeforeApplying:
                    throw Dropped();
                case FakeAdlsFaultKind.TimeOut:
                    throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing.", new TimeoutException("The operation was canceled."));
                case FakeAdlsFaultKind.Before:
                    fault.Step();
                    break;
                case FakeAdlsFaultKind.CrashBeforeApplying:
                    await fault.Caller.CancelAsync();
                    throw new OperationCanceledException(cancellationToken);
            }
            HttpResponseMessage response;
            lock (gate)
            {
                response = endpoint switch
                {
                    _ when fileSystem != FileSystem || FileSystemExists == false => endpoint == "dfs"
                        ? Error(endpoint, HttpStatusCode.NotFound, "FilesystemNotFound", "The specified filesystem does not exist.", isHead)
                        : Error(endpoint, HttpStatusCode.NotFound, "ContainerNotFound", "The specified container does not exist.", isHead),
                    "dfs" => Dfs(received, body),
                    "blob" => Blob(received, body, isHead),
                    _ => NotImplemented(received, isHead)
                };
                CheckFinalNames(received);
            }
            if (fault?.Kind == FakeAdlsFaultKind.DropAfterApplying)
            {
                response.Dispose();
                throw Dropped();
            }
            if (fault?.Kind == FakeAdlsFaultKind.CrashAfterApplying)
            {
                response.Dispose();
                await fault.Caller.CancelAsync();
                throw new OperationCanceledException(cancellationToken);
            }
            return Echo(response, received);
        }

        HttpResponseMessage Dfs(FakeAdlsRequest request, byte[] body)
        {
            if (request.Path.Length == 0)
            {
                return request.Method == "GET" && request.Query.TryGetValue("resource", out var scope) && scope == "filesystem"
                    ? List(request)
                    : NotImplemented(request, isHead: false);
            }
            if (request.Method == "PUT" && request.Query.TryGetValue("mode", out var mode) && mode == "legacy" && request.Query.Count == 1)
            {
                return Rename(request);
            }
            if (request.Method == "PUT" && request.Query.TryGetValue("resource", out var resource) && resource is "file" or "directory")
            {
                return Create(request, resource == "directory");
            }
            if (request.Method == "PATCH" && request.Action == "append")
            {
                return Append(request, body);
            }
            if (request.Method == "PATCH" && request.Action == "flush")
            {
                return Flush(request, body);
            }
            if (request.Method == "DELETE" && request.Query.Count == 0)
            {
                return Delete(request);
            }
            return NotImplemented(request, isHead: false);
        }

        /// <summary>
        /// Path - Create with <c>mode=legacy</c> and <c>x-ms-rename-source</c> (datalakestoragegen2/path/create), a file
        /// only, with <c>If-None-Match: *</c> or no condition. "By default, the destination is overwritten": without the
        /// condition a file at the name is replaced, and recorded in <see cref="Replaced"/>; with it, a taken name fails
        /// the condition as a create does. A missing source is 404 SourcePathNotFound, checked after the destination
        /// unless <see cref="RenameChecksSourceFirst"/>; a rename doesn't create folders, so a missing parent is 404
        /// RenameDestinationParentPathNotFound ("The APIs require that you create all folders in the path before doing
        /// the move", Microsoft staff on AzureStorageExplorer #4576). The file keeps its content, MD5 and ETag, and the 201
        /// carries the ETag (the SDK's recording RenameAsyncAsync.json). It raises BlobRenamed with <c>RenameFile</c>, its
        /// subject the destination (azure/event-grid/event-schema-blob-storage); the event carries no length, and the one
        /// recorded is the file's.
        /// </summary>
        HttpResponseMessage Rename(FakeAdlsRequest request)
        {
            var ifNoneMatch = request.Header("If-None-Match");
            if (request.Header("x-ms-rename-source") is not { } renameSource || ifNoneMatch is not (null or "*") || request.Header("If-Match") != null
                || request.Headers.Keys.Any(name => name.StartsWith("x-ms-source-", StringComparison.OrdinalIgnoreCase)))
            {
                return NotImplemented(request, isHead: false);
            }
            var prefix = $"/{FileSystem}/";
            if (renameSource.StartsWith(prefix, StringComparison.Ordinal) == false || renameSource.Contains('?'))
            {
                return NotImplemented(request, isHead: false);
            }
            var source = Uri.UnescapeDataString(renameSource[prefix.Length..]);
            if (CanWrite == false || CanRename == false)
            {
                return Error("dfs", HttpStatusCode.Forbidden, "AuthorizationPermissionMismatch", "This request is not authorized to perform this operation using this permission.", isHead: false);
            }
            var sourceExists = entries.TryGetValue(source, out var entry);
            if (RenameChecksSourceFirst && sourceExists == false)
            {
                return SourceNotFound();
            }
            var taken = entries.TryGetValue(request.Path, out var existing);
            if (taken && ifNoneMatch == "*")
            {
                return DocumentedStatuses
                    ? Error("dfs", HttpStatusCode.PreconditionFailed, "ConditionNotMet", "The condition specified using HTTP conditional header(s) is not met.", isHead: false)
                    : Error("dfs", HttpStatusCode.Conflict, "PathAlreadyExists", "The specified path already exists.", isHead: false);
            }
            if (sourceExists == false)
            {
                return SourceNotFound();
            }
            if (entry.IsDirectory)
            {
                return NotImplemented(request, isHead: false);
            }
            if (taken && existing.IsDirectory)
            {
                return Error("dfs", HttpStatusCode.Conflict, "InvalidSourceOrDestinationResourceType", "The source and destination resource type must be identical.", isHead: false);
            }
            var slash = request.Path.LastIndexOf('/');
            if (slash > 0 && (entries.TryGetValue(request.Path[..slash], out var parent) == false || parent.IsDirectory == false))
            {
                return Error("dfs", HttpStatusCode.NotFound, "RenameDestinationParentPathNotFound", "The parent directory of the destination path does not exist.", isHead: false);
            }
            if (taken && existing.Committed.Length > 0)
            {
                replaced.Add(request.Path);
            }
            entries.Remove(source);
            entries[request.Path] = entry;
            events.Add(("RenameFile", request.Path, entry.Committed.Length));
            var response = Respond(HttpStatusCode.Created, []);
            if (RenameReturnsETag)
            {
                response.Headers.TryAddWithoutValidation("ETag", entry.ETag);
            }
            response.Content.Headers.LastModified = LastModified;
            return response;

            static HttpResponseMessage SourceNotFound() => Error("dfs", HttpStatusCode.NotFound, "SourcePathNotFound", "The source path for a rename operation does not exist.", isHead: false);
        }

        /// <summary>
        /// Path - Delete of a file (datalakestoragegen2/path/delete): no query, no condition, as the publisher sends it;
        /// 200; a missing path 404 PathNotFound. It raises BlobDeleted with <c>DeleteFile</c>.
        /// </summary>
        HttpResponseMessage Delete(FakeAdlsRequest request)
        {
            if (request.Header("If-Match") != null || request.Header("If-None-Match") != null)
            {
                return NotImplemented(request, isHead: false);
            }
            if (CanWrite == false || CanDelete == false)
            {
                return Error("dfs", HttpStatusCode.Forbidden, "AuthorizationPermissionMismatch", "This request is not authorized to perform this operation using this permission.", isHead: false);
            }
            if (entries.TryGetValue(request.Path, out var entry) == false)
            {
                return Error("dfs", HttpStatusCode.NotFound, "PathNotFound", "The specified path does not exist.", isHead: false);
            }
            if (entry.IsDirectory)
            {
                return NotImplemented(request, isHead: false);
            }
            entries.Remove(request.Path);
            deleted.Add(request.Path);
            events.Add(("DeleteFile", request.Path, entry.Committed.Length));
            return Respond(HttpStatusCode.OK, []);
        }

        /// <summary>
        /// Path - List (datalakestoragegen2/filesystem/list-paths): the paths in <c>directory</c>, named from the file
        /// system's root, in name order, <see cref="ListPageSize"/> to a page with <c>x-ms-continuation</c> when more
        /// follow; numbers and booleans as JSON strings, ETags unquoted, <c>isDirectory</c> only on directories; a missing
        /// directory 404 PathNotFound.
        /// </summary>
        HttpResponseMessage List(FakeAdlsRequest request)
        {
            if (request.Query.Keys.Except(["resource", "directory", "recursive", "upn", "continuation", "maxResults"]).Any())
            {
                return NotImplemented(request, isHead: false);
            }
            if (CanRead == false)
            {
                return Error("dfs", HttpStatusCode.Forbidden, "AuthorizationPermissionMismatch", "This request is not authorized to perform this operation using this permission.", isHead: false);
            }
            var folder = request.Query.TryGetValue("directory", out var directory) ? directory.Trim('/') : string.Empty;
            if (folder.Length > 0)
            {
                if (entries.TryGetValue(folder, out var folderEntry) == false)
                {
                    return Error("dfs", HttpStatusCode.NotFound, "PathNotFound", "The specified path does not exist.", isHead: false);
                }
                if (folderEntry.IsDirectory == false)
                {
                    return NotImplemented(request, isHead: false);
                }
            }
            var recursive = request.Query.TryGetValue("recursive", out var recursiveText) && recursiveText == "true";
            var under = folder.Length == 0 ? string.Empty : folder + "/";
            var names = entries.Keys
                .Where(name => name.StartsWith(under, StringComparison.Ordinal) && (recursive || name.IndexOf('/', under.Length) < 0))
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToList();
            var start = request.Query.TryGetValue("continuation", out var continuation) ? int.Parse(continuation, CultureInfo.InvariantCulture) : 0;
            var size = request.Query.TryGetValue("maxResults", out var maxResults) ? Math.Min(ListPageSize, int.Parse(maxResults, CultureInfo.InvariantCulture)) : ListPageSize;
            var page = names.Skip(start).Take(size).Select(name =>
            {
                var entry = entries[name];
                var path = new Dictionary<string, string>
                {
                    ["name"] = name,
                    ["contentLength"] = entry.Committed.Length.ToString(CultureInfo.InvariantCulture),
                    ["etag"] = entry.ETag.Trim('"'),
                    ["lastModified"] = LastModified.ToString("R", CultureInfo.InvariantCulture),
                    ["owner"] = "$superuser",
                    ["group"] = "$superuser",
                    ["permissions"] = entry.IsDirectory ? "rwxr-x---" : "rw-r-----",
                };
                if (entry.IsDirectory)
                {
                    path["isDirectory"] = "true";
                }
                return path;
            }).ToList();
            var response = Respond(HttpStatusCode.OK, JsonSerializer.SerializeToUtf8Bytes(new { paths = page }));
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            if (start + page.Count < names.Count)
            {
                response.Headers.TryAddWithoutValidation("x-ms-continuation", (start + page.Count).ToString(CultureInfo.InvariantCulture));
            }
            return response;
        }

        /// <summary>
        /// Path - Create (datalakestoragegen2/path/create): overwrites by default; with <c>If-None-Match: *</c> an
        /// existing path fails the condition, 409 PathAlreadyExists (field reports, the SDK's own handling) or 412
        /// ConditionNotMet (specifying-conditional-headers-for-blob-service-operations). Parent directories are created
        /// as needed. A created file has length 0 until its flush, and raises BlobCreated with <c>CreateFile</c>
        /// (azure/event-grid/event-schema-blob-storage).
        /// </summary>
        HttpResponseMessage Create(FakeAdlsRequest request, bool isDirectory)
        {
            if (CanWrite == false)
            {
                return Error("dfs", HttpStatusCode.Forbidden, "AuthorizationPermissionMismatch", "This request is not authorized to perform this operation using this permission.", isHead: false);
            }
            var exists = entries.TryGetValue(request.Path, out var existing);
            var ifNoneMatch = request.Header("If-None-Match");
            if (ifNoneMatch != null && ifNoneMatch != "*" || request.Header("If-Match") != null)
            {
                return NotImplemented(request, isHead: false);
            }
            if (exists && ifNoneMatch == "*")
            {
                return DocumentedStatuses
                    ? Error("dfs", HttpStatusCode.PreconditionFailed, "ConditionNotMet", "The condition specified using HTTP conditional header(s) is not met.", isHead: false)
                    : Error("dfs", HttpStatusCode.Conflict, "PathAlreadyExists", "The specified path already exists.", isHead: false);
            }
            if (exists && existing.IsDirectory != isDirectory)
            {
                return Error("dfs", HttpStatusCode.Conflict, "ResourceTypeMismatch", "The resource type specified in the request does not match the type of the resource.", isHead: false);
            }
            if (exists && existing.Committed.Length > 0)
            {
                replaced.Add(request.Path);
            }
            var entry = CreateEntry(request.Path, isDirectory);
            if (isDirectory == false)
            {
                events.Add(("CreateFile", request.Path, 0));
                if (IsControlPath(request.Path) == false)
                {
                    contentWrites.Add($"create {request.Path}");
                }
            }
            var response = Respond(HttpStatusCode.Created, []);
            response.Headers.TryAddWithoutValidation("ETag", entry.ETag);
            return response;
        }

        /// <summary>
        /// Path - Update, append (datalakestoragegen2/path/update): <c>position</c> says where the data goes; conditions
        /// are invalid; a Content-MD5 is verified (400 Md5Mismatch) and not stored. The data "is not immediately
        /// flushed, or written, to the file", and the 202 carries no ETag, so the file's ETag stays as it was until the
        /// flush. Contiguity is checked only at the flush. An overlapping or gapped append isn't documented ("Concurrent
        /// writes to the same file using multiple clients are not supported"): the fake's choice is to hold each append
        /// by its position, a later one at the same position replacing the earlier.
        /// </summary>
        HttpResponseMessage Append(FakeAdlsRequest request, byte[] body)
        {
            if (entries.TryGetValue(request.Path, out var entry) == false || entry.IsDirectory)
            {
                return Error("dfs", HttpStatusCode.NotFound, "PathNotFound", "The specified path does not exist.", isHead: false);
            }
            if (CanWrite == false)
            {
                return Error("dfs", HttpStatusCode.Forbidden, "AuthorizationPermissionMismatch", "This request is not authorized to perform this operation using this permission.", isHead: false);
            }
            if (entry.WrittenByBlobApi)
            {
                return Error("dfs", HttpStatusCode.Conflict, "InvalidFlushOperation", "The resource was created or modified by the Blob Service API and cannot be written to by the Data Lake Storage Service API.", isHead: false);
            }
            if (request.Header("If-Match") != null || request.Header("If-None-Match") != null)
            {
                return Error("dfs", HttpStatusCode.BadRequest, "InvalidHeaderValue", "Conditional headers are not supported on append.", isHead: false);
            }
            if (request.Query.TryGetValue("position", out var positionText) == false || long.TryParse(positionText, NumberStyles.None, CultureInfo.InvariantCulture, out var position) == false)
            {
                return Error("dfs", HttpStatusCode.BadRequest, "InvalidQueryParameterValue", "The position is missing or invalid.", isHead: false);
            }
            if (request.Header("Content-MD5") is { } contentMd5 && contentMd5 != Convert.ToBase64String(MD5.HashData(body)))
            {
                return Error("dfs", HttpStatusCode.BadRequest, "Md5Mismatch", "The MD5 value specified in the request did not match with the MD5 value calculated by the server.", isHead: false);
            }
            if (IsControlPath(request.Path) == false)
            {
                contentWrites.Add($"append {request.Path}");
            }
            entry.Held[position] = body;
            return Respond(HttpStatusCode.Accepted, []);
        }

        /// <summary>
        /// Path - Update, flush (datalakestoragegen2/path/update): <c>position</c> is the file's length after the data,
        /// which must run contiguously from the flushed length (400 InvalidFlushPosition); Content-Length 0; If-Match
        /// optional (412 ConditionNotMet); <c>x-ms-content-md5</c> stored, not verified, and cleared when absent; a file
        /// the Blob API wrote can't be flushed (409 InvalidFlushOperation). With <c>close=true</c> it raises BlobCreated
        /// with <c>FlushWithClose</c>.
        /// </summary>
        HttpResponseMessage Flush(FakeAdlsRequest request, byte[] body)
        {
            if (entries.TryGetValue(request.Path, out var entry) == false || entry.IsDirectory)
            {
                return Error("dfs", HttpStatusCode.NotFound, "PathNotFound", "The specified path does not exist.", isHead: false);
            }
            if (CanWrite == false)
            {
                return Error("dfs", HttpStatusCode.Forbidden, "AuthorizationPermissionMismatch", "This request is not authorized to perform this operation using this permission.", isHead: false);
            }
            if (entry.WrittenByBlobApi)
            {
                return Error("dfs", HttpStatusCode.Conflict, "InvalidFlushOperation", "The resource was created or modified by the Blob Service API and cannot be written to by the Data Lake Storage Service API.", isHead: false);
            }
            if (request.Header("If-None-Match") != null || request.Header("If-Modified-Since") != null || request.Header("If-Unmodified-Since") != null)
            {
                return NotImplemented(request, isHead: false);
            }
            if (request.Header("If-Match") is { } ifMatch && ifMatch != entry.ETag)
            {
                return Error("dfs", HttpStatusCode.PreconditionFailed, "ConditionNotMet", "The condition specified using HTTP conditional header(s) is not met.", isHead: false);
            }
            if (body.Length != 0 || request.Query.TryGetValue("position", out var positionText) == false || long.TryParse(positionText, NumberStyles.None, CultureInfo.InvariantCulture, out var position) == false)
            {
                return Error("dfs", HttpStatusCode.BadRequest, "InvalidFlushPosition", "The uploaded data is not contiguous or the position query parameter value is not equal to the length of the file after appending the uploaded data.", isHead: false);
            }
            using var data = new MemoryStream();
            data.Write(entry.Committed);
            while (data.Length < position && entry.Held.TryGetValue(data.Length, out var piece))
            {
                data.Write(piece);
            }
            if (data.Length != position)
            {
                return Error("dfs", HttpStatusCode.BadRequest, "InvalidFlushPosition", "The uploaded data is not contiguous or the position query parameter value is not equal to the length of the file after appending the uploaded data.", isHead: false);
            }
            if (data.Length > entry.Committed.Length && IsControlPath(request.Path) == false)
            {
                contentWrites.Add($"flush {request.Path}");
            }
            entry.Committed = data.ToArray();
            entry.Held.Clear();
            entry.ContentMd5 = request.Header("x-ms-content-md5") is { } md5 ? Convert.FromBase64String(md5) : null;
            entry.ETag = NewETag();
            if (request.Query.TryGetValue("close", out var close) && close == "true")
            {
                events.Add(("FlushWithClose", request.Path, entry.Committed.Length));
            }
            var response = Respond(HttpStatusCode.OK, []);
            response.Headers.TryAddWithoutValidation("ETag", entry.ETag);
            return response;
        }

        HttpResponseMessage Blob(FakeAdlsRequest request, byte[] body, bool isHead)
        {
            if (request.Path.Length == 0)
            {
                return request.Method == "GET" && request.Query.TryGetValue("restype", out var restype) && restype == "container" && request.Query.Count == 1
                    ? CanRead ? Respond(HttpStatusCode.OK, []) : Error("blob", HttpStatusCode.Forbidden, "AuthorizationPermissionMismatch", "This request is not authorized to perform this operation using this permission.", isHead)
                    : NotImplemented(request, isHead);
            }
            if (request.Query.Count > 0)
            {
                return NotImplemented(request, isHead);
            }
            return request.Method switch
            {
                "HEAD" => Properties(request, withBody: false),
                "GET" => Properties(request, withBody: true),
                "PUT" when request.Header("x-ms-blob-type") == "BlockBlob" => PutBlob(request, body),
                _ => NotImplemented(request, isHead)
            };
        }

        /// <summary>
        /// Get Blob Properties and Get Blob (get-blob-properties): Content-Length, Content-MD5 when one is set, a quoted
        /// ETag, <c>x-ms-resource-type</c> on HNS accounts, no body for HEAD; a missing blob 404 BlobNotFound, its code
        /// in <c>x-ms-error-code</c> (status-and-error-codes2). A directory carries <c>hdi_isfolder</c>.
        /// </summary>
        HttpResponseMessage Properties(FakeAdlsRequest request, bool withBody)
        {
            var isHead = withBody == false;
            if (CanRead == false)
            {
                return Error("blob", HttpStatusCode.Forbidden, "AuthorizationPermissionMismatch", "This request is not authorized to perform this operation using this permission.", isHead);
            }
            if (entries.TryGetValue(request.Path, out var entry) == false)
            {
                return Error("blob", HttpStatusCode.NotFound, "BlobNotFound", "The specified blob does not exist.", isHead);
            }
            var response = Respond(HttpStatusCode.OK, withBody ? entry.Committed : []);
            response.Content.Headers.ContentLength = entry.Committed.Length;
            response.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(entry.ContentType);
            response.Content.Headers.LastModified = LastModified;
            if (entry.ContentMd5 != null)
            {
                response.Content.Headers.ContentMD5 = entry.ContentMd5;
            }
            response.Headers.TryAddWithoutValidation("ETag", entry.ETag);
            response.Headers.TryAddWithoutValidation("x-ms-blob-type", "BlockBlob");
            response.Headers.TryAddWithoutValidation("x-ms-resource-type", entry.IsDirectory ? "directory" : "file");
            if (entry.IsDirectory)
            {
                response.Headers.TryAddWithoutValidation("x-ms-meta-hdi_isfolder", "true");
            }
            return response;
        }

        /// <summary>
        /// Put Blob, one request (put-blob; specifying-conditional-headers-for-blob-service-operations): with
        /// <c>If-None-Match: *</c> an existing blob fails, 409 BlobAlreadyExists (field reports) or 412 (the documented
        /// status); <c>If-Match</c> on a missing blob isn't documented, 412 (indirect field reports) or 404 BlobNotFound;
        /// a different ETag 412 ConditionNotMet; Content-MD5 verified (400 Md5Mismatch), and the blob's MD5 stored. The
        /// Blob API may overwrite a file the Data Lake API wrote, but the Data Lake API can't then append to it
        /// (azure/storage/blobs/data-lake-storage-known-issues). Raises BlobCreated with <c>PutBlob</c>.
        /// </summary>
        HttpResponseMessage PutBlob(FakeAdlsRequest request, byte[] body)
        {
            if (CanWrite == false)
            {
                return Error("blob", HttpStatusCode.Forbidden, "AuthorizationPermissionMismatch", "This request is not authorized to perform this operation using this permission.", isHead: false);
            }
            if (request.Header("Content-MD5") is { } contentMd5 && contentMd5 != Convert.ToBase64String(MD5.HashData(body)))
            {
                return Error("blob", HttpStatusCode.BadRequest, "Md5Mismatch", "The MD5 value specified in the request did not match with the MD5 value calculated by the server.", isHead: false);
            }
            var exists = entries.TryGetValue(request.Path, out var existing);
            var ifNoneMatch = request.Header("If-None-Match");
            var ifMatch = request.Header("If-Match");
            if (ifNoneMatch != null && (ifNoneMatch != "*" || ifMatch != null))
            {
                return NotImplemented(request, isHead: false);
            }
            if (ifNoneMatch == "*" && exists)
            {
                return DocumentedStatuses
                    ? Error("blob", HttpStatusCode.PreconditionFailed, "ConditionNotMet", "The condition specified using HTTP conditional header(s) is not met.", isHead: false)
                    : Error("blob", HttpStatusCode.Conflict, "BlobAlreadyExists", "The specified blob already exists.", isHead: false);
            }
            if (ifMatch != null && exists == false)
            {
                return DocumentedStatuses
                    ? Error("blob", HttpStatusCode.NotFound, "BlobNotFound", "The specified blob does not exist.", isHead: false)
                    : Error("blob", HttpStatusCode.PreconditionFailed, "ConditionNotMet", "The condition specified using HTTP conditional header(s) is not met.", isHead: false);
            }
            if (ifMatch != null && ifMatch != existing.ETag)
            {
                return Error("blob", HttpStatusCode.PreconditionFailed, "ConditionNotMet", "The condition specified using HTTP conditional header(s) is not met.", isHead: false);
            }
            if (exists && existing.IsDirectory)
            {
                return Error("blob", HttpStatusCode.Conflict, "OperationNotAllowedOnPath", "The operation is not allowed on a directory.", isHead: false);
            }
            if (exists && existing.Committed.Length > 0)
            {
                replaced.Add(request.Path);
            }
            if (IsControlPath(request.Path) == false)
            {
                contentWrites.Add($"put {request.Path}");
            }
            var entry = CreateEntry(request.Path, isDirectory: false);
            entry.Committed = body;
            entry.ContentMd5 = MD5.HashData(body);
            entry.ContentType = request.Header("x-ms-blob-content-type") ?? "application/octet-stream";
            entry.WrittenByBlobApi = true;
            events.Add(("PutBlob", request.Path, body.Length));
            var response = Respond(HttpStatusCode.Created, []);
            response.Headers.TryAddWithoutValidation("ETag", entry.ETag);
            response.Content.Headers.ContentMD5 = entry.ContentMd5;
            response.Content.Headers.LastModified = LastModified;
            return response;
        }

        /// <summary>
        /// Records each file of the publisher's outside <c>_publisher/</c> that isn't complete after
        /// <paramref name="request"/>.
        /// </summary>
        void CheckFinalNames(FakeAdlsRequest request)
        {
            foreach (var (path, entry) in entries)
            {
                if (entry.IsDirectory || entry.Seeded || IsControlPath(path))
                {
                    continue;
                }
                var md5 = entry.ContentMd5 == null ? "no MD5" : entry.ContentMd5.AsSpan().SequenceEqual(MD5.HashData(entry.Committed)) ? null : "an MD5 not its content's";
                if (entry.Held.Count > 0 || entry.Committed.Length == 0 || md5 != null)
                {
                    violations.Add($"After {request.Endpoint} {request.Method} {request.Action} {request.Path}: {path} holds {entry.Committed.Length} bytes, {entry.Held.Count} appends held, {md5 ?? "its MD5"}.");
                }
            }
        }

        /// <summary>
        /// A new entry at <paramref name="path"/>, replacing any, with its parent directories made as needed.
        /// </summary>
        Entry CreateEntry(string path, bool isDirectory)
        {
            var slash = path.LastIndexOf('/');
            for (var parent = slash < 0 ? null : path[..slash]; parent != null; parent = parent.LastIndexOf('/') is var index && index < 0 ? null : parent[..index])
            {
                if (entries.ContainsKey(parent) == false)
                {
                    entries[parent] = new Entry { IsDirectory = true, ETag = NewETag() };
                }
            }
            var entry = new Entry { IsDirectory = isDirectory, ETag = NewETag() };
            entries[path] = entry;
            return entry;
        }

        string NewETag() => $"\"0x8DE{Interlocked.Increment(ref etagCounter):X12}\"";

        static Dictionary<string, string> ParseQuery(string query)
        {
            var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var equals = pair.IndexOf('=');
                parameters[Uri.UnescapeDataString(equals < 0 ? pair : pair[..equals])] = equals < 0 ? string.Empty : Uri.UnescapeDataString(pair[(equals + 1)..]);
            }
            return parameters;
        }

        static HttpRequestException Dropped() => new("An error occurred while sending the request.", new IOException("The response ended prematurely."));

        static HttpResponseMessage Respond(HttpStatusCode status, byte[] body) => new(status) { Content = new ByteArrayContent(body) };

        static HttpResponseMessage Echo(HttpResponseMessage response, FakeAdlsRequest request)
        {
            response.Headers.TryAddWithoutValidation("x-ms-request-id", "fake-adls-request");
            if (request.Header("x-ms-version") is { } version)
            {
                response.Headers.TryAddWithoutValidation("x-ms-version", version);
            }
            if (request.Header("x-ms-client-request-id") is { } clientRequestId)
            {
                response.Headers.TryAddWithoutValidation("x-ms-client-request-id", clientRequestId);
            }
            return response;
        }

        /// <summary>
        /// An error in the endpoint's form, its code in <c>x-ms-error-code</c> too and its message as the reason phrase:
        /// JSON <c>{"error":{"code","message"}}</c> from the Data Lake endpoint, XML <c>&lt;Error&gt;</c> from the Blob
        /// endpoint, no body for a HEAD.
        /// </summary>
        static HttpResponseMessage Error(string endpoint, HttpStatusCode status, string code, string message, bool isHead)
        {
            HttpResponseMessage response;
            if (isHead)
            {
                response = Respond(status, []);
            }
            else if (endpoint == "dfs")
            {
                response = Respond(status, JsonSerializer.SerializeToUtf8Bytes(new { error = new { code, message } }));
                response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            }
            else
            {
                response = Respond(status, Encoding.UTF8.GetBytes($"<?xml version=\"1.0\" encoding=\"utf-8\"?><Error><Code>{SecurityElement.Escape(code)}</Code><Message>{SecurityElement.Escape(message)}</Message></Error>"));
                response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/xml");
            }
            response.Headers.TryAddWithoutValidation("x-ms-error-code", code);
            response.ReasonPhrase = message;
            return response;
        }

        static HttpResponseMessage NotImplemented(FakeAdlsRequest request, bool isHead) => Error(request.Endpoint, HttpStatusCode.NotImplemented, "NotImplemented", $"The fake doesn't implement {request.Method} on the {request.Endpoint} endpoint for '{request.Path}' with query '{string.Join("&", request.Query.Keys)}'.", isHead);

        sealed class Entry
        {
            public bool IsDirectory { get; init; }
            public byte[] Committed { get; set; } = [];
            public SortedDictionary<long, byte[]> Held { get; } = new();
            public string ETag { get; set; }
            public byte[] ContentMd5 { get; set; }
            public bool WrittenByBlobApi { get; set; }
            public string ContentType { get; set; } = "application/octet-stream";

            /// <summary>Whether the test put it there, as another writer's.</summary>
            public bool Seeded { get; set; }
        }
    }

    /// <summary>
    /// A token the fakes never check.
    /// </summary>
    sealed class FakeTokenCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) => new("fake-token-never-logged", DateTimeOffset.MaxValue);

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) => ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }
}
