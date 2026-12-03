using Azure.Core;
using Azure.Identity;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The destination contract on an ADLS Gen2 file system: the real SDK clients over the in-memory fake, under a
    /// directory. Each derived class picks the statuses the fake answers where the documentation and the field reports
    /// disagree. After every request, no final name may hold an incomplete file of the publisher's.
    /// </summary>
    public abstract class AdlsGen2ContractTests : DestinationContractTests
    {
        const string Root = "geotab/analytics";
        const string TemporaryFolder = Root + "/" + AdlsGen2Destination.TemporaryFolder + "/";
        readonly FakeAdlsGen2 store = new("gcapfakeaccount", "analytics");
        readonly AdlsGen2Destination destination;

        protected AdlsGen2ContractTests(bool documentedStatuses)
        {
            store.DocumentedStatuses = documentedStatuses;
            destination = store.Destination(Root);
        }

        public override void Dispose()
        {
            base.Dispose();
            Assert.Empty(store.Violations);
            Assert.Empty(store.ContentWritesAtFinalNames);
        }

        protected override IDestination Destination => destination;

        protected override bool CanInjectFaults => true;

        // A file commits at its rename into place.
        protected override void InjectAmbiguousCreate(string path) => store.Inject(FakeAdlsFault.DropAfterApplying, request => request.IsRename && request.Path == $"{Root}/{path}");

        protected override void InjectTransientFailure() => store.Inject(FakeAdlsFault.Answer(HttpStatusCode.ServiceUnavailable, "ServerBusy"));

        protected override void InjectAccessDenied() => store.CanWrite = false;

        // Temporary files are deleted; a published name never is.
        protected override (IReadOnlyCollection<string> Deleted, IReadOnlyCollection<string> Replaced)? Mutations => (Relative(store.Deleted.Where(path => path.StartsWith(TemporaryFolder, StringComparison.Ordinal) == false)), Relative(store.Replaced));

        static List<string> Relative(IEnumerable<string> paths) => paths.Select(path => path.StartsWith(Root + "/", StringComparison.Ordinal) ? path[(Root.Length + 1)..] : path).ToList();
    }

    /// <summary>
    /// The contract with the statuses the service is reported to answer: 409 for a name that exists, 412 for
    /// <c>If-Match</c> on a missing blob.
    /// </summary>
    public sealed class AdlsGen2DestinationContractTests : AdlsGen2ContractTests
    {
        public AdlsGen2DestinationContractTests()
            : base(documentedStatuses: false)
        {
        }
    }

    /// <summary>
    /// The contract with the documented statuses: 412 for a name that exists, 404 for <c>If-Match</c> on a missing blob.
    /// </summary>
    public sealed class AdlsGen2DocumentedStatusesContractTests : AdlsGen2ContractTests
    {
        public AdlsGen2DocumentedStatusesContractTests()
            : base(documentedStatuses: true)
        {
        }
    }

    /// <summary>
    /// ADLS Gen2's own rules for a publish: a temporary file renamed into place and closed there, and what each request
    /// carries; a new day's folder; a name that exists, under each status; lost responses; the marker on the Blob
    /// endpoint; the lookups and the hints; and throttling, timeouts, dropped connections and a credential that can't sign
    /// in. After every request, no final name may hold an incomplete file of the publisher's.
    /// </summary>
    public sealed class AdlsGen2DestinationTests : IDisposable
    {
        const string Root = "geotab/analytics";
        const string TemporaryFolder = Root + "/" + AdlsGen2Destination.TemporaryFolder;
        readonly string folder = Path.Combine(Path.GetTempPath(), "gcap-destination-tests", Guid.NewGuid().ToString("N"));
        readonly FakeAdlsGen2 store = new("gcapfakeaccount", "analytics");
        readonly AdlsGen2Destination destination;

        public AdlsGen2DestinationTests()
        {
            Directory.CreateDirectory(folder);
            // The day's folder, there since its first file; a new day's is the 22nd's.
            store.SeedDirectory($"{Root}/LogRecords2/2026/10/21");
            destination = store.Destination(Root);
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
            Assert.Empty(store.Violations);
            Assert.Empty(store.ContentWritesAtFinalNames);
        }

        static CancellationToken Token => TestContext.Current.CancellationToken;

        static string NewDataPath(int day = 21) => $"LogRecords2/2026/10/{day}/LogRecords2_202610{day}170000_0a1b2c3d4e5f_stream_{Guid.NewGuid():N}.parquet";

        static string Md5Of(FileChecksums checksums) => Convert.ToBase64String(Convert.FromHexString(checksums.Md5));

        (string Path, FileChecksums Checksums) LocalFile(string content) => DestinationTestFiles.Write(folder, content);

        IEnumerable<string> Shapes => store.Requests.Select(request => request.Shape);

        /// <summary>
        /// A credential whose sign-in isn't configured, as an <see cref="EnvironmentCredential"/> without its variables.
        /// </summary>
        sealed class UnavailableCredential : TokenCredential
        {
            public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) => throw new CredentialUnavailableException("EnvironmentCredential authentication unavailable. Environment variables are not fully configured.");

            public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) => ValueTask.FromResult(GetToken(requestContext, cancellationToken));
        }

        [Fact]
        public async Task APublish_WritesATemporaryFile_RenamesItIntoPlace_AndClosesItThere()
        {
            var path = NewDataPath();
            var target = $"{Root}/{path}";
            var bytes = RandomNumberGenerator.GetBytes(2 * AdlsGen2Destination.AppendBytes + 1000);
            var file = DestinationTestFiles.Write(folder, bytes);
            string renamed = null;
            store.Inject(FakeAdlsFault.Before(() => renamed = store.ETagOf(target)), request => request.IsClose);

            Assert.Equal(CreateFileOutcome.Created, (await destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token)).Outcome);

            var requests = store.Requests;
            Assert.Equal(["dfs PUT file", "dfs PATCH append", "dfs PATCH append", "dfs PATCH append", "dfs PATCH flush", "dfs PUT rename", "dfs PATCH flush close"], requests.Select(request => request.Shape));
            var temporary = requests[0].Path;
            Assert.Matches($"^{Regex.Escape(TemporaryFolder)}/[0-9a-f]{{32}}\\.tmp$", temporary);
            Assert.All(requests.Take(5), request => Assert.Equal(temporary, request.Path));
            Assert.Equal("*", requests[0].Header("If-None-Match"));
            var position = 0;
            foreach (var append in requests.Skip(1).Take(3))
            {
                var length = Math.Min(AdlsGen2Destination.AppendBytes, bytes.Length - position);
                Assert.Equal(position.ToString(CultureInfo.InvariantCulture), append.Query["position"]);
                Assert.Equal(Convert.ToBase64String(MD5.HashData(bytes.AsSpan(position, length))), append.Header("Content-MD5"));
                Assert.Null(append.Header("If-Match"));
                position += length;
            }
            // The temporary file's flush: its MD5, not closed, and no condition, since the file is this attempt's alone.
            var flush = requests[4];
            Assert.Equal(bytes.Length.ToString(CultureInfo.InvariantCulture), flush.Query["position"]);
            Assert.Equal("false", flush.Query["close"]);
            Assert.Equal(Md5Of(file.Checksums), flush.Header("x-ms-content-md5"));
            Assert.Null(flush.Header("If-Match"));
            // The rename, only onto a free name.
            var rename = requests[5];
            Assert.Equal(target, rename.Path);
            Assert.Equal("legacy", rename.Query["mode"]);
            Assert.Equal($"/analytics/{temporary}", rename.Header("x-ms-rename-source"));
            Assert.Equal("*", rename.Header("If-None-Match"));
            // The close at the final name: no data, the MD5 again, on the ETag the file kept through its rename, quoted.
            var close = requests[6];
            Assert.Equal(target, close.Path);
            Assert.Equal(bytes.Length.ToString(CultureInfo.InvariantCulture), close.Query["position"]);
            Assert.Equal(Md5Of(file.Checksums), close.Header("x-ms-content-md5"));
            Assert.StartsWith("\"", renamed);
            Assert.Equal(renamed, close.Header("If-Match"));
            Assert.Equal(bytes, store.ContentOf(target));
            Assert.Equal([("CreateFile", temporary, 0L), ("RenameFile", target, (long)bytes.Length), ("FlushWithClose", target, (long)bytes.Length)], store.Events);
            Assert.Empty(store.TemporaryFiles);
            Assert.True((await destination.GetFileAsync(path, Token)).Holds(file.Checksums));
        }

        [Fact]
        public async Task ARenameAnsweredWithoutAnETag_IsReadBack_BeforeItsClose()
        {
            store.RenameReturnsETag = false;
            var path = NewDataPath();
            var file = LocalFile("PAR1 renamed, no ETag PAR1");

            Assert.Equal(CreateFileOutcome.Created, (await destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token)).Outcome);

            Assert.Equal(["dfs PUT file", "dfs PATCH append", "dfs PATCH flush", "dfs PUT rename", "blob HEAD", "dfs PATCH flush close"], Shapes);
            Assert.Equal($"{Root}/{path}", store.Requests[4].Path);
            Assert.Single(store.Events, entry => entry.Api == "FlushWithClose");
        }

        [Fact]
        public async Task ANewDaysFolder_IsCreatedWhenTheRenameFindsItMissing_ThenTheRenameIsTriedOnceMore()
        {
            var path = NewDataPath(day: 22);
            var file = LocalFile("PAR1 the day's first file PAR1");

            Assert.Equal(CreateFileOutcome.Created, (await destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token)).Outcome);

            Assert.Equal(["dfs PUT file", "dfs PATCH append", "dfs PATCH flush", "dfs PUT rename", "dfs PUT directory", "blob HEAD", "dfs PUT rename", "dfs PATCH flush close"], Shapes);
            var requests = store.Requests;
            Assert.Equal($"{Root}/LogRecords2/2026/10/22", requests[4].Path);
            Assert.Equal("*", requests[4].Header("If-None-Match"));
            Assert.Equal(requests[0].Path, requests[5].Path);
            Assert.Equal(Encoding.UTF8.GetBytes("PAR1 the day's first file PAR1"), store.ContentOf($"{Root}/{path}"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AMissingFolderReportedForOneThatExists_IsClearedByReadingTheTemporaryFile_ThenTheRenameIsRepeated(bool documentedStatuses)
        {
            store.DocumentedStatuses = documentedStatuses;
            // A field report: the error for a folder that exists, after a node's crash, cleared by reading the source.
            store.Inject(FakeAdlsFault.Answer(HttpStatusCode.NotFound, "RenameDestinationParentPathNotFound"), request => request.IsRename);
            var file = LocalFile("PAR1 a spurious missing folder PAR1");

            Assert.Equal(CreateFileOutcome.Created, (await destination.CreateFileIfAbsentAsync(NewDataPath(), file.Path, file.Checksums, Token)).Outcome);

            Assert.Equal(["dfs PUT file", "dfs PATCH append", "dfs PATCH flush", "dfs PUT rename", "dfs PUT directory", "blob HEAD", "dfs PUT rename", "dfs PATCH flush close"], Shapes);
        }

        [Fact]
        public async Task AFolderStillMissingAfterItsCreate_FailsThePublish_AndItsTemporaryFileIsDeleted()
        {
            store.Inject(FakeAdlsFault.Answer(HttpStatusCode.NotFound, "RenameDestinationParentPathNotFound"), request => request.IsRename);
            store.Inject(FakeAdlsFault.Answer(HttpStatusCode.NotFound, "RenameDestinationParentPathNotFound"), request => request.IsRename);
            var path = NewDataPath();
            var file = LocalFile("PAR1 never renamed PAR1");

            var exception = await Assert.ThrowsAsync<DestinationException>(() => destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token));

            Assert.StartsWith($"Renaming a temporary file to analytics/{Root}/{path} on ADLS Gen2 account gcapfakeaccount failed: 404 RenameDestinationParentPathNotFound", exception.Message);
            Assert.Equal(["dfs PUT file", "dfs PATCH append", "dfs PATCH flush", "dfs PUT rename", "dfs PUT directory", "blob HEAD", "dfs PUT rename", "dfs DELETE"], Shapes);
            Assert.Empty(store.TemporaryFiles);
            Assert.Null(store.ContentOf($"{Root}/{path}"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ANameHoldingAnotherFile_IsReportedWithItsMd5_NeverWritten_AndTheTemporaryFileIsDeleted(bool documentedStatuses)
        {
            store.DocumentedStatuses = documentedStatuses;
            var path = NewDataPath();
            var target = $"{Root}/{path}";
            var first = LocalFile("PAR1 the first file PAR1");
            var second = LocalFile("PAR1 a second file PAR1");
            await destination.CreateFileIfAbsentAsync(path, first.Path, first.Checksums, Token);
            var published = store.ETagOf(target);
            store.ClearRequests();

            var taken = await destination.CreateFileIfAbsentAsync(path, second.Path, second.Checksums, Token);

            Assert.Equal(CreateFileOutcome.AlreadyExists, taken.Outcome);
            Assert.True(taken.ExistingChecksum.Matches(first.Checksums));
            Assert.Equal(["dfs PUT file", "dfs PATCH append", "dfs PATCH flush", "dfs PUT rename", "dfs DELETE", "blob HEAD"], Shapes);
            Assert.Equal(store.Requests[0].Path, store.Requests[4].Path);
            Assert.Equal(published, store.ETagOf(target));
            Assert.Equal(Encoding.UTF8.GetBytes("PAR1 the first file PAR1"), store.ContentOf(target));
            Assert.Single(store.Events, entry => entry.Api == "FlushWithClose");
            Assert.Empty(store.TemporaryFiles);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ANameHoldingThisFile_IsClosedAgain_OnTheETagRead(bool documentedStatuses)
        {
            store.DocumentedStatuses = documentedStatuses;
            var path = NewDataPath();
            var target = $"{Root}/{path}";
            var file = LocalFile("PAR1 published twice PAR1");
            await destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token);
            var published = store.ETagOf(target);
            store.ClearRequests();

            var again = await destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token);

            Assert.Equal(CreateFileOutcome.AlreadyExists, again.Outcome);
            Assert.True(again.HoldsFile(file.Checksums));
            Assert.Equal(["dfs PUT file", "dfs PATCH append", "dfs PATCH flush", "dfs PUT rename", "dfs DELETE", "blob HEAD", "dfs PATCH flush close"], Shapes);
            var close = store.Requests[6];
            Assert.Equal(target, close.Path);
            Assert.Equal(published, close.Header("If-Match"));
            Assert.Equal(Md5Of(file.Checksums), close.Header("x-ms-content-md5"));
            // A second event for the same path, which both consumers take once.
            Assert.Equal(2, store.Events.Count(entry => entry == ("FlushWithClose", target, file.Checksums.SizeBytes)));
            Assert.Empty(store.Replaced);
        }

        [Fact]
        public async Task ANameHoldingAnotherFileOfTheSameSize_IsNeverClosed_AndKeepsItsMd5()
        {
            var path = NewDataPath();
            var target = $"{Root}/{path}";
            var first = LocalFile("PAR1 the first file PAR1");
            var second = LocalFile("PAR1 the other file PAR1");
            // Only the checksum tells them apart: a close would store the second's MD5 on the first's bytes.
            Assert.Equal(first.Checksums.SizeBytes, second.Checksums.SizeBytes);
            await destination.CreateFileIfAbsentAsync(path, first.Path, first.Checksums, Token);
            var published = store.ETagOf(target);
            store.ClearRequests();

            var taken = await destination.CreateFileIfAbsentAsync(path, second.Path, second.Checksums, Token);
            var announced = await destination.AnnounceFileAsync(path, second.Checksums, Token);

            Assert.False(taken.HoldsFile(second.Checksums));
            Assert.True(taken.ExistingChecksum.Matches(first.Checksums));
            Assert.False(announced.Holds(second.Checksums));
            Assert.DoesNotContain(store.Requests, request => request.IsClose);
            Assert.Equal(published, store.ETagOf(target));
            Assert.True((await destination.GetFileAsync(path, Token)).Holds(first.Checksums));
        }

        [Fact]
        public async Task ARenameRefusedAsAnOverwrite_MeansTheNameIsTaken()
        {
            var path = NewDataPath();
            var first = LocalFile("PAR1 there first PAR1");
            var second = LocalFile("PAR1 refused as an overwrite PAR1");
            await destination.CreateFileIfAbsentAsync(path, first.Path, first.Checksums, Token);
            store.ClearRequests();
            // A field report has this for a rename onto a name that exists, with a SAS.
            store.Inject(FakeAdlsFault.Answer(HttpStatusCode.Forbidden, "UnauthorizedBlobOverwrite"), request => request.IsRename);

            var taken = await destination.CreateFileIfAbsentAsync(path, second.Path, second.Checksums, Token);

            Assert.Equal(CreateFileOutcome.AlreadyExists, taken.Outcome);
            Assert.True(taken.ExistingChecksum.Matches(first.Checksums));
            Assert.Equal(["dfs PUT file", "dfs PATCH append", "dfs PATCH flush", "dfs PUT rename", "dfs DELETE", "blob HEAD"], Shapes);
            Assert.Empty(store.TemporaryFiles);
        }

        [Fact]
        public async Task AnotherWritersFileAtTheNameBeforeTheRename_IsReportedWithTheirChecksum()
        {
            var path = NewDataPath();
            var target = $"{Root}/{path}";
            var theirs = Encoding.UTF8.GetBytes("PAR1 the other writer's file PAR1");
            store.Inject(FakeAdlsFault.Before(() => store.Seed(target, theirs)), request => request.IsRename);
            var file = LocalFile("PAR1 ours, renamed second PAR1");

            var result = await destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token);

            Assert.Equal(CreateFileOutcome.AlreadyExists, result.Outcome);
            Assert.True(result.ExistingChecksum.Matches(DestinationTestFiles.ChecksumsOf(theirs)));
            Assert.False(result.HoldsFile(file.Checksums));
            Assert.Equal(theirs, store.ContentOf(target));
            Assert.Empty(store.TemporaryFiles);
        }

        [Fact]
        public async Task AFileReplacedBetweenItsRenameAndItsClose_IsReportedAsTheirs_AndNotClosed()
        {
            var path = NewDataPath();
            var target = $"{Root}/{path}";
            var theirs = Encoding.UTF8.GetBytes("PAR1 put there in between PAR1");
            store.Inject(FakeAdlsFault.Before(() => store.Seed(target, theirs)), request => request.IsClose);
            var file = LocalFile("PAR1 renamed, then replaced PAR1");

            var result = await destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token);

            Assert.Equal(CreateFileOutcome.AlreadyExists, result.Outcome);
            Assert.True(result.ExistingChecksum.Matches(DestinationTestFiles.ChecksumsOf(theirs)));
            Assert.Equal(["dfs PUT file", "dfs PATCH append", "dfs PATCH flush", "dfs PUT rename", "dfs PATCH flush close", "blob HEAD"], Shapes);
            Assert.DoesNotContain(store.Events, entry => entry.Api == "FlushWithClose");
            Assert.Equal(theirs, store.ContentOf(target));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AnEmptyFileAtTheName_IsAnotherWritersFile_AndNeverCompleted(bool byBlobApi)
        {
            var path = NewDataPath();
            var target = $"{Root}/{path}";
            if (byBlobApi)
            {
                store.Seed(target, [], byBlobApi: true);
            }
            else
            {
                // Another writer's create, its append never flushed.
                store.SeedCreatedOnly(target, (0, Encoding.UTF8.GetBytes("PAR1 half a file")));
            }
            var file = LocalFile("PAR1 meets an empty file PAR1");

            var result = await destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token);

            Assert.Equal(CreateFileOutcome.AlreadyExists, result.Outcome);
            Assert.False(result.HoldsFile(file.Checksums));
            Assert.Equal(["dfs PUT file", "dfs PATCH append", "dfs PATCH flush", "dfs PUT rename", "dfs DELETE", "blob HEAD"], Shapes);
            Assert.Empty(store.ContentOf(target));
            var state = await destination.GetFileAsync(path, Token);
            Assert.Equal(DestinationFileStatus.Complete, state.Status);
            Assert.Equal(0, state.SizeBytes);
        }

        [Fact]
        public async Task ACopyOfThisFileTheBlobApiWrote_CantBeClosed_AndIsAPermanentFailure_ThatSaysWhy()
        {
            var path = NewDataPath();
            var target = $"{Root}/{path}";
            var bytes = Encoding.UTF8.GetBytes("PAR1 restored through the Blob API PAR1");
            store.Seed(target, bytes, byBlobApi: true);
            var file = DestinationTestFiles.Write(folder, bytes);

            var exception = await Assert.ThrowsAsync<DestinationException>(() => destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token));

            Assert.True(exception.IsPermanent);
            Assert.StartsWith($"Closing analytics/{target} on ADLS Gen2 account gcapfakeaccount failed: 409 InvalidFlushOperation", exception.Message);
            Assert.Contains("written through the Blob API", exception.Message);
            Assert.Equal(bytes, store.ContentOf(target));
            Assert.Empty(store.TemporaryFiles);
        }

        [Fact]
        public async Task AFileWithoutAnMd5_OrADirectory_AtTheName_IsReportedWithNoChecksum_WhichNeverMatches()
        {
            var path = NewDataPath();
            var file = LocalFile("PAR1 put by another writer PAR1");
            store.Seed($"{Root}/{path}", Encoding.UTF8.GetBytes("PAR1 put by another writer PAR1"), withMd5: false);

            var result = await destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token);
            Assert.Equal(CreateFileOutcome.AlreadyExists, result.Outcome);
            Assert.Null(result.ExistingChecksum);
            Assert.False(result.HoldsFile(file.Checksums));
            Assert.Null((await destination.GetFileAsync(path, Token)).Checksum);

            var taken = NewDataPath();
            store.SeedDirectory($"{Root}/{taken}");
            var onFolder = await destination.CreateFileIfAbsentAsync(taken, file.Path, file.Checksums, Token);
            Assert.Equal(CreateFileOutcome.AlreadyExists, onFolder.Outcome);
            Assert.Null(onFolder.ExistingChecksum);
            var state = await destination.GetFileAsync(taken, Token);
            Assert.Equal(DestinationFileStatus.Complete, state.Status);
            Assert.Null(state.Checksum);
            Assert.Empty(store.TemporaryFiles);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ATemporaryFilesCreateWhoseResponseWasLost_IsMetByTheSdksRetry_AndThePublishGoesOn(bool documentedStatuses)
        {
            store.DocumentedStatuses = documentedStatuses;
            var path = NewDataPath();
            var file = LocalFile("PAR1 created, then the connection dropped PAR1");
            store.Inject(FakeAdlsFault.DropAfterApplying, request => request.Shape == "dfs PUT file");

            Assert.Equal(CreateFileOutcome.Created, (await destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token)).Outcome);

            Assert.Equal(["dfs PUT file", "dfs PUT file", "dfs PATCH append", "dfs PATCH flush", "dfs PUT rename", "dfs PATCH flush close"], Shapes);
            Assert.Equal([$"{Root}/{path}"], store.Files);
            Assert.Empty(store.Replaced);
        }

        [Fact]
        public async Task ATemporaryFilesFlushWhoseResponseWasLost_IsSentAgainByTheSdk_AndThePublishGoesOn()
        {
            var file = LocalFile("PAR1 flushed, then the connection dropped PAR1");
            store.Inject(FakeAdlsFault.DropAfterApplying, request => request.Shape == "dfs PATCH flush");

            Assert.Equal(CreateFileOutcome.Created, (await destination.CreateFileIfAbsentAsync(NewDataPath(), file.Path, file.Checksums, Token)).Outcome);

            Assert.Equal(["dfs PUT file", "dfs PATCH append", "dfs PATCH flush", "dfs PATCH flush", "dfs PUT rename", "dfs PATCH flush close"], Shapes);
            Assert.Single(store.Events, entry => entry.Api == "FlushWithClose");
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public async Task ARenameWhoseResponseWasLost_IsMetByTheSdksRetry_AndTheFileIsClosedAtItsName(bool documentedStatuses, bool renameChecksSourceFirst)
        {
            store.DocumentedStatuses = documentedStatuses;
            store.RenameChecksSourceFirst = renameChecksSourceFirst;
            var path = NewDataPath();
            var target = $"{Root}/{path}";
            var file = LocalFile("PAR1 renamed, then the connection dropped PAR1");
            store.Inject(FakeAdlsFault.DropAfterApplying, request => request.IsRename);

            var result = await destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token);

            Assert.True(result.HoldsFile(file.Checksums));
            // The retry finds the name taken, by this file, or the temporary file gone; either way the name is read.
            string[] expected = renameChecksSourceFirst
                ? ["dfs PUT file", "dfs PATCH append", "dfs PATCH flush", "dfs PUT rename", "dfs PUT rename", "blob HEAD", "dfs PATCH flush close"]
                : ["dfs PUT file", "dfs PATCH append", "dfs PATCH flush", "dfs PUT rename", "dfs PUT rename", "dfs DELETE", "blob HEAD", "dfs PATCH flush close"];
            Assert.Equal(expected, Shapes);
            Assert.Single(store.Events, entry => entry == ("FlushWithClose", target, file.Checksums.SizeBytes));
            Assert.Empty(store.TemporaryFiles);
            Assert.Empty(store.Deleted);
        }

        [Fact]
        public async Task ACloseWhoseResponseWasLost_FailsItsConditionOnTheSdksRetry_AndIsSentAgainOnTheETagRead()
        {
            var path = NewDataPath();
            var target = $"{Root}/{path}";
            var file = LocalFile("PAR1 closed, then the connection dropped PAR1");
            store.Inject(FakeAdlsFault.DropAfterApplying, request => request.IsClose);

            Assert.Equal(CreateFileOutcome.Created, (await destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token)).Outcome);

            Assert.Equal(["dfs PUT file", "dfs PATCH append", "dfs PATCH flush", "dfs PUT rename", "dfs PATCH flush close", "dfs PATCH flush close", "blob HEAD", "dfs PATCH flush close"], Shapes);
            // A close that may not have happened is sent again, never assumed.
            Assert.Equal(2, store.Events.Count(entry => entry == ("FlushWithClose", target, file.Checksums.SizeBytes)));
        }

        [Fact]
        public async Task ACloseWhoseConditionKeepsFailing_IsTransient_AndTheNextAttemptClosesTheFile()
        {
            var path = NewDataPath();
            var target = $"{Root}/{path}";
            var file = LocalFile("PAR1 its close overtaken three times PAR1");
            for (var i = 0; i < 3; i++)
            {
                store.Inject(FakeAdlsFault.Answer(HttpStatusCode.PreconditionFailed, "ConditionNotMet"), request => request.IsClose);
            }

            var exception = await Assert.ThrowsAsync<DestinationException>(() => destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token));
            Assert.False(exception.IsPermanent);
            Assert.Contains("failed its condition 3 times", exception.Message);
            Assert.Equal(["dfs PUT file", "dfs PATCH append", "dfs PATCH flush", "dfs PUT rename", "dfs PATCH flush close", "blob HEAD", "dfs PATCH flush close", "blob HEAD", "dfs PATCH flush close"], Shapes);
            Assert.DoesNotContain(store.Events, entry => entry.Api == "FlushWithClose");

            // Complete at its name but never announced: the caller's next attempt closes it.
            var again = await destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token);
            Assert.True(again.HoldsFile(file.Checksums));
            Assert.Single(store.Events, entry => entry == ("FlushWithClose", target, file.Checksums.SizeBytes));
        }

        [Fact]
        public async Task ATemporaryFileGoneBeforeItsRename_WithNothingAtTheName_IsTransient_AndTheNextAttemptPublishes()
        {
            var path = NewDataPath();
            var file = LocalFile("PAR1 swept from under it PAR1");
            store.Inject(FakeAdlsFault.Before(() => store.Remove(store.TemporaryFiles.Single())), request => request.IsRename);

            var exception = await Assert.ThrowsAsync<DestinationException>(() => destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token));
            Assert.False(exception.IsPermanent);
            Assert.Equal(["dfs PUT file", "dfs PATCH append", "dfs PATCH flush", "dfs PUT rename", "blob HEAD"], Shapes);

            Assert.Equal(CreateFileOutcome.Created, (await destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token)).Outcome);
        }

        [Fact]
        public async Task TheMarker_IsPutAndReadOnTheBlobEndpoint_WithItsMd5AndItsCondition()
        {
            var first = Encoding.UTF8.GetBytes("{\"version\":1}");
            var second = Encoding.UTF8.GetBytes("{\"version\":2}");

            var version = await destination.CreateMarkerAsync(first, Token);
            var create = Assert.Single(store.Requests);
            Assert.Equal("blob PUT", create.Shape);
            Assert.Equal($"{Root}/_publisher/marker.json", create.Path);
            Assert.Equal("BlockBlob", create.Header("x-ms-blob-type"));
            Assert.Equal("*", create.Header("If-None-Match"));
            Assert.Null(create.Header("If-Match"));
            Assert.Equal(Convert.ToBase64String(MD5.HashData(first)), create.Header("Content-MD5"));
            Assert.Equal("application/json", create.Header("x-ms-blob-content-type"));

            store.ClearRequests();
            var replaced = await destination.ReplaceMarkerAsync(second, version, Token);
            var replace = Assert.Single(store.Requests);
            Assert.Equal(version, replace.Header("If-Match"));
            Assert.Null(replace.Header("If-None-Match"));
            Assert.Equal(Convert.ToBase64String(MD5.HashData(second)), replace.Header("Content-MD5"));

            store.ClearRequests();
            var read = await destination.ReadMarkerAsync(Token);
            Assert.Equal(second, read.Content);
            Assert.Equal(replaced, read.Version);
            Assert.Equal(["blob GET"], Shapes);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AMarkerWriteWhoseResponseWasLost_EndsAsAConflict_ForTheCallerToCheckItsWriteId(bool documentedStatuses)
        {
            store.DocumentedStatuses = documentedStatuses;
            store.Inject(FakeAdlsFault.DropAfterApplying, request => request.Method == "PUT");
            await Assert.ThrowsAsync<MarkerConflictException>(() => destination.CreateMarkerAsync(Encoding.UTF8.GetBytes("{\"write_id\":\"a\"}"), Token));
            var created = await destination.ReadMarkerAsync(Token);
            Assert.Equal("{\"write_id\":\"a\"}", Encoding.UTF8.GetString(created.Content));

            store.Inject(FakeAdlsFault.DropAfterApplying, request => request.Method == "PUT");
            await Assert.ThrowsAsync<MarkerConflictException>(() => destination.ReplaceMarkerAsync(Encoding.UTF8.GetBytes("{\"write_id\":\"b\"}"), created.Version, Token));
            Assert.Equal("{\"write_id\":\"b\"}", Encoding.UTF8.GetString((await destination.ReadMarkerAsync(Token)).Content));
        }

        [Fact]
        public async Task ALookup_TellsAMissingFileFromAMissingFileSystem()
        {
            Assert.Equal(DestinationFileState.Absent, await destination.GetFileAsync(NewDataPath(), Token));
            Assert.Null(await destination.ReadMarkerAsync(Token));

            store.FileSystemExists = false;
            var lookup = await Assert.ThrowsAsync<DestinationException>(() => destination.GetFileAsync(NewDataPath(), Token));
            Assert.True(lookup.IsPermanent);
            Assert.Contains("404 ContainerNotFound", lookup.Message);
            Assert.Contains("The file system analytics doesn't exist in account gcapfakeaccount.", lookup.Message);
            var marker = await Assert.ThrowsAsync<DestinationException>(() => destination.ReadMarkerAsync(Token));
            Assert.True(marker.IsPermanent);
            Assert.Contains("404 ContainerNotFound", marker.Message);
        }

        [Fact]
        public async Task ServerBusy_IsRetriedByTheSdk_ThenReportedAsTransient()
        {
            var file = LocalFile("PAR1 throttled PAR1");
            store.Inject(FakeAdlsFault.Answer(HttpStatusCode.ServiceUnavailable, "ServerBusy"));
            Assert.Equal(CreateFileOutcome.Created, (await destination.CreateFileIfAbsentAsync(NewDataPath(), file.Path, file.Checksums, Token)).Outcome);
            Assert.Equal(["dfs PUT file", "dfs PUT file", "dfs PATCH append", "dfs PATCH flush", "dfs PUT rename", "dfs PATCH flush close"], Shapes);

            store.ClearRequests();
            for (var i = 0; i < 6; i++)
            {
                store.Inject(FakeAdlsFault.Answer(HttpStatusCode.ServiceUnavailable, "ServerBusy"));
            }
            var exception = await Assert.ThrowsAsync<DestinationException>(() => destination.CreateFileIfAbsentAsync(NewDataPath(), file.Path, file.Checksums, Token));
            Assert.False(exception.IsPermanent);
            Assert.Contains("503 ServerBusy", exception.Message);
            Assert.Equal(6, store.Requests.Count);
        }

        [Fact]
        public async Task DroppedConnectionsAndTimeouts_AreTransientDestinationFailures()
        {
            var file = LocalFile("PAR1 never answered PAR1");
            for (var i = 0; i < 6; i++)
            {
                store.Inject(FakeAdlsFault.DropBeforeApplying);
            }
            var dropped = await Assert.ThrowsAsync<DestinationException>(() => destination.CreateFileIfAbsentAsync(NewDataPath(), file.Path, file.Checksums, Token));
            Assert.False(dropped.IsPermanent);
            Assert.Equal(6, store.Requests.Count);

            for (var i = 0; i < 6; i++)
            {
                store.Inject(FakeAdlsFault.TimeOut);
            }
            var timedOut = await Assert.ThrowsAsync<DestinationException>(() => destination.CreateFileIfAbsentAsync(NewDataPath(), file.Path, file.Checksums, Token));
            Assert.False(timedOut.IsPermanent);
            Assert.Empty(store.Files);
        }

        [Fact]
        public async Task ACredentialThatCantSignIn_IsPermanent_AndNothingIsSent()
        {
            var signedOut = store.Destination(Root, new UnavailableCredential());
            var file = LocalFile("PAR1 never signed in PAR1");

            var create = await Assert.ThrowsAsync<DestinationException>(() => signedOut.CreateFileIfAbsentAsync(NewDataPath(), file.Path, file.Checksums, Token));
            Assert.True(create.IsPermanent);
            Assert.Contains("CredentialUnavailableException", create.Message);
            var probe = await Assert.ThrowsAsync<DestinationException>(() => signedOut.ProbeAsync(Token));
            Assert.True(probe.IsPermanent);
            Assert.Empty(store.Requests);
        }

        [Fact]
        public async Task AnEmptyBuiltFile_IsRefused_AndNothingIsSent()
        {
            var file = DestinationTestFiles.Write(folder, Array.Empty<byte>());

            await Assert.ThrowsAsync<ArgumentException>(() => destination.CreateFileIfAbsentAsync(NewDataPath(), file.Path, file.Checksums, Token));
            Assert.Empty(store.Requests);
        }

        [Fact]
        public async Task TheBuiltFileIsHashedBeforeTheCreate_SoAFileChangedInPlaceSendsNothing()
        {
            var file = LocalFile("PAR1 measured as built PAR1");
            await File.WriteAllTextAsync(file.Path, "PAR1 MEASURED as built PAR1", Token);
            Assert.Equal(file.Checksums.SizeBytes, new FileInfo(file.Path).Length);

            await Assert.ThrowsAsync<LocalFileChangedException>(() => destination.CreateFileIfAbsentAsync(NewDataPath(), file.Path, file.Checksums, Token));
            Assert.Empty(store.Requests);
        }

        [Fact]
        public async Task AFileChangedAfterItWasHashed_IsNeverFlushed_ItsTemporaryFileIsDeleted_AndTheNextAttemptPublishes()
        {
            var path = NewDataPath();
            var target = $"{Root}/{path}";
            var file = LocalFile("PAR1 measured as built PAR1");
            store.Inject(FakeAdlsFault.Before(() => File.WriteAllText(file.Path, "PAR1 MEASURED as built PAR1")), request => request.Shape == "dfs PUT file");

            var exception = await Assert.ThrowsAsync<LocalFileChangedException>(() => destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token));
            Assert.Contains("Nothing was published", exception.Message);
            Assert.Equal(["dfs PUT file", "dfs PATCH append", "dfs DELETE"], Shapes);
            Assert.Empty(store.TemporaryFiles);
            Assert.Null(store.ContentOf(target));

            await File.WriteAllTextAsync(file.Path, "PAR1 measured as built PAR1", Token);
            Assert.Equal(CreateFileOutcome.Created, (await destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token)).Outcome);
            Assert.Equal(Encoding.UTF8.GetBytes("PAR1 measured as built PAR1"), store.ContentOf(target));
        }

        [Fact]
        public async Task AtTheFileSystemsRoot_APathIsItself_AndTheDescriptionNamesNoCredential()
        {
            var atRoot = store.Destination(null);
            var path = NewDataPath();
            var file = LocalFile("PAR1 at the root PAR1");

            await atRoot.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token);

            Assert.Equal([path], store.Files);
            Assert.Equal("ADLS Gen2 account gcapfakeaccount, file system analytics", atRoot.Description);
            Assert.Equal("ADLS Gen2 account gcapfakeaccount, file system analytics, directory geotab/analytics/", destination.Description);
            Assert.DoesNotContain("fake-token", destination.Description);
        }

        [Theory]
        [InlineData("https://gcapfakeaccount.dfs.core.windows.net", "https://gcapfakeaccount.blob.core.windows.net/")]
        [InlineData("https://gcapfakeaccount.dfs.core.usgovcloudapi.net/", "https://gcapfakeaccount.blob.core.usgovcloudapi.net/")]
        [InlineData("https://gcapfakeaccount.dfs.core.usgovcloudapi.net", "https://gcapfakeaccount.blob.core.usgovcloudapi.net/")]
        [InlineData("https://gcapfakeaccount.z13.dfs.storage.azure.net", "https://gcapfakeaccount.z13.blob.storage.azure.net/")]
        [InlineData("https://gcapfakeaccount.DFS.core.windows.net:8443/", "https://gcapfakeaccount.blob.core.windows.net:8443/")]
        public void TheBlobEndpoint_IsTheDataLakeHostWithDfsTurnedIntoBlob(string dfsEndpoint, string blobEndpoint)
        {
            Assert.Equal(new Uri(blobEndpoint), AdlsGen2Destination.BlobEndpointFor(new Uri(dfsEndpoint)));
        }

        [Fact]
        public void AHostWithoutDfs_NeedsItsBlobEndpointSet()
        {
            var exception = Assert.Throws<DestinationException>(() => AdlsGen2Destination.BlobEndpointFor(new Uri("https://storage.contoso.example/")));

            Assert.True(exception.IsPermanent);
            Assert.Contains("PublisherSettings:Destination:AdlsGen2:BlobEndpoint", exception.Message);
        }
    }
}
