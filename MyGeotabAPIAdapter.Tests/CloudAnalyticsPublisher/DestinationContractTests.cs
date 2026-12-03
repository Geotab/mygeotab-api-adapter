using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The contract every destination meets, run on each: the local destination on a temporary folder,
    /// each cloud store's fake, and a real bucket or account when one is configured.
    /// <list type="bullet">
    /// <item>a file is created only if its name is free; a name taken by other content is reported with the checksum the
    /// store keeps, and the same content again is recognized as an earlier attempt that committed;</item>
    /// <item>a create that committed although the caller saw an error ends with one file, not two;</item>
    /// <item>an announcement finds the name absent, holding the file, or holding another, and changes no content;</item>
    /// <item>a local file that doesn't match its checksums is never published;</item>
    /// <item>the marker is created only if absent and swapped only from the version read;</item>
    /// <item>each store's documented errors are the ones handled: a transient failure is retried or reported as
    /// transient, a refusal as permanent;</item>
    /// <item>nothing is deleted or overwritten, apart from the marker.</item>
    /// </list>
    /// A derived class supplies the destination and, where its store can, the faults.
    /// </summary>
    public abstract class DestinationContractTests : IDisposable
    {
        /// <summary>
        /// A folder for the test's local files.
        /// </summary>
        protected readonly string WorkFolder = Path.Combine(Path.GetTempPath(), "gcap-destination-tests", Guid.NewGuid().ToString("N"));

        protected DestinationContractTests()
        {
            Directory.CreateDirectory(WorkFolder);
        }

        public virtual void Dispose()
        {
            try
            {
                Directory.Delete(WorkFolder, recursive: true);
            }
            catch (IOException)
            {
            }
        }

        /// <summary>
        /// The destination under test; the same one throughout a test.
        /// </summary>
        protected abstract IDestination Destination { get; }

        /// <summary>
        /// Whether the store can inject the faults below.
        /// </summary>
        protected virtual bool CanInjectFaults => false;

        /// <summary>
        /// Makes the next create of <paramref name="path"/> commit at the store and then fail as a dropped connection
        /// would, before its response reaches the caller.
        /// </summary>
        protected virtual void InjectAmbiguousCreate(string path) => throw new NotSupportedException();

        /// <summary>
        /// Makes the next request fail the way the store fails transiently: throttled, or a dropped connection.
        /// </summary>
        protected virtual void InjectTransientFailure() => throw new NotSupportedException();

        /// <summary>
        /// Makes every later write fail the way the store refuses one: access denied.
        /// </summary>
        protected virtual void InjectAccessDenied() => throw new NotSupportedException();

        /// <summary>
        /// The published names the store has deleted and those it has replaced, relative to the root, or null when the
        /// store can't say (a real account).
        /// </summary>
        protected virtual (IReadOnlyCollection<string> Deleted, IReadOnlyCollection<string> Replaced)? Mutations => null;

        protected static CancellationToken Token => TestContext.Current.CancellationToken;

        /// <summary>
        /// A data file's path no other test uses.
        /// </summary>
        protected static string NewDataPath() => $"LogRecords2/2026/10/21/LogRecords2_20261021170000_0a1b2c3d4e5f_stream_{Guid.NewGuid():N}.parquet";

        /// <summary>
        /// Writes a local file holding <paramref name="content"/>.
        /// </summary>
        protected (string Path, FileChecksums Checksums) LocalFile(string content) => DestinationTestFiles.Write(WorkFolder, content);

        [Fact]
        public async Task AFileIsCreatedOnce_AndANameTakenByOtherContentIsReportedWithItsStoredChecksum()
        {
            var path = NewDataPath();
            var first = LocalFile("PAR1 the first file PAR1");
            var second = LocalFile("PAR1 another file entirely PAR1");

            var created = await Destination.CreateFileIfAbsentAsync(path, first.Path, first.Checksums, Token);
            Assert.Equal(CreateFileOutcome.Created, created.Outcome);
            Assert.True(created.HoldsFile(first.Checksums));

            var taken = await Destination.CreateFileIfAbsentAsync(path, second.Path, second.Checksums, Token);
            Assert.Equal(CreateFileOutcome.AlreadyExists, taken.Outcome);
            Assert.NotNull(taken.ExistingChecksum);
            Assert.True(taken.ExistingChecksum.Matches(first.Checksums));
            Assert.False(taken.HoldsFile(second.Checksums));

            var state = await Destination.GetFileAsync(path, Token);
            Assert.Equal(DestinationFileStatus.Complete, state.Status);
            Assert.True(state.Checksum.Matches(first.Checksums));
            Assert.Equal(first.Checksums.SizeBytes, state.SizeBytes);
        }

        [Fact]
        public async Task TheSameFileAgain_IsAlreadyThereWithItsOwnChecksum()
        {
            var path = NewDataPath();
            var file = LocalFile("PAR1 published twice PAR1");
            Assert.Equal(CreateFileOutcome.Created, (await Destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token)).Outcome);

            var again = await Destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token);
            Assert.Equal(CreateFileOutcome.AlreadyExists, again.Outcome);
            Assert.True(again.HoldsFile(file.Checksums));
        }

        [Fact]
        public async Task AFileIsLookedUp_AbsentOrCompleteWithItsChecksumAndSize()
        {
            var path = NewDataPath();
            Assert.Equal(DestinationFileState.Absent, await Destination.GetFileAsync(path, Token));

            var file = LocalFile(new string('x', 70_000));
            await Destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token);
            var state = await Destination.GetFileAsync(path, Token);
            Assert.Equal(DestinationFileStatus.Complete, state.Status);
            Assert.Equal(70_000, state.SizeBytes);
            Assert.True(state.Checksum.Matches(file.Checksums));
            Assert.Equal(DestinationFileState.Absent, await Destination.GetFileAsync(NewDataPath(), Token));
        }

        [Fact]
        public async Task AnAnnouncement_FindsTheNameAbsent_HoldingTheFile_OrHoldingAnother_AndChangesNoContent()
        {
            var path = NewDataPath();
            var file = LocalFile("PAR1 announced PAR1");
            // The same size: only the checksum tells them apart.
            var other = LocalFile("PAR1 renounced PAR1");
            Assert.Equal(file.Checksums.SizeBytes, other.Checksums.SizeBytes);
            Assert.Equal(DestinationFileState.Absent, await Destination.AnnounceFileAsync(path, file.Checksums, Token));
            Assert.Equal(DestinationFileState.Absent, await Destination.GetFileAsync(path, Token));

            await Destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token);
            var announced = await Destination.AnnounceFileAsync(path, file.Checksums, Token);
            Assert.Equal(DestinationFileStatus.Complete, announced.Status);
            Assert.True(announced.Holds(file.Checksums));
            Assert.Equal(file.Checksums.SizeBytes, announced.SizeBytes);

            var anothers = await Destination.AnnounceFileAsync(path, other.Checksums, Token);
            Assert.False(anothers.Holds(other.Checksums));
            Assert.True(anothers.Checksum.Matches(file.Checksums));
            Assert.True((await Destination.GetFileAsync(path, Token)).Holds(file.Checksums));
        }

        [Fact]
        public async Task ALocalFileThatDoesntMatchItsChecksums_IsNeverPublished()
        {
            var path = NewDataPath();
            var file = LocalFile("PAR1 as measured PAR1");
            await File.WriteAllTextAsync(file.Path, "PAR1 torn later!! PAR1", Token);

            await Assert.ThrowsAsync<LocalFileChangedException>(() => Destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token));
            Assert.Equal(DestinationFileState.Absent, await Destination.GetFileAsync(path, Token));
        }

        [Fact]
        public async Task ALocalFileChangedInPlace_ToOtherBytesOfTheSameSize_IsNeverPublished()
        {
            var path = NewDataPath();
            var file = LocalFile("PAR1 measured as built PAR1");
            await File.WriteAllTextAsync(file.Path, "PAR1 MEASURED as built PAR1", Token);
            Assert.Equal(file.Checksums.SizeBytes, new FileInfo(file.Path).Length);

            await Assert.ThrowsAsync<LocalFileChangedException>(() => Destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token));
            Assert.Equal(DestinationFileState.Absent, await Destination.GetFileAsync(path, Token));
        }

        [Fact]
        public async Task AMissingLocalFile_IsALocalFileChange_NotTheDestinations()
        {
            var path = NewDataPath();
            var file = LocalFile("PAR1 deleted before its publish PAR1");
            File.Delete(file.Path);

            await Assert.ThrowsAsync<LocalFileChangedException>(() => Destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token));
            Assert.Equal(DestinationFileState.Absent, await Destination.GetFileAsync(path, Token));
        }

        [Fact]
        public async Task TheMarkerIsAbsentThenCreatedOnlyIfAbsent()
        {
            Assert.Null(await Destination.ReadMarkerAsync(Token));
            var version = await Destination.CreateMarkerAsync(Encoding.UTF8.GetBytes("{\"layout_version\":1,\"version\":1}"), Token);

            var read = await Destination.ReadMarkerAsync(Token);
            Assert.Equal("{\"layout_version\":1,\"version\":1}", Encoding.UTF8.GetString(read.Content));
            Assert.Equal(version, read.Version);

            await Assert.ThrowsAsync<MarkerConflictException>(() => Destination.CreateMarkerAsync(Encoding.UTF8.GetBytes("{\"other\":true}"), Token));
            Assert.Equal("{\"layout_version\":1,\"version\":1}", Encoding.UTF8.GetString((await Destination.ReadMarkerAsync(Token)).Content));
        }

        [Fact]
        public async Task TheMarkerIsSwappedOnlyFromTheVersionRead()
        {
            var first = await Destination.CreateMarkerAsync(Encoding.UTF8.GetBytes("{\"version\":1}"), Token);
            var second = await Destination.ReplaceMarkerAsync(Encoding.UTF8.GetBytes("{\"version\":2}"), first, Token);
            Assert.NotEqual(first, second);

            await Assert.ThrowsAsync<MarkerConflictException>(() => Destination.ReplaceMarkerAsync(Encoding.UTF8.GetBytes("{\"version\":3,\"stale\":true}"), first, Token));
            var read = await Destination.ReadMarkerAsync(Token);
            Assert.Equal("{\"version\":2}", Encoding.UTF8.GetString(read.Content));
            Assert.Equal(second, read.Version);

            var third = await Destination.ReplaceMarkerAsync(Encoding.UTF8.GetBytes("{\"version\":3}"), read.Version, Token);
            Assert.Equal(third, (await Destination.ReadMarkerAsync(Token)).Version);
        }

        [Fact]
        public async Task AnAbsentMarkerCantBeReplaced()
        {
            await Assert.ThrowsAsync<MarkerConflictException>(() => Destination.ReplaceMarkerAsync(Encoding.UTF8.GetBytes("{\"version\":1}"), "\"0x8DE0000000000001\"", Token));
            Assert.Null(await Destination.ReadMarkerAsync(Token));
        }

        [Theory]
        [InlineData("")]
        [InlineData("LogRecords2")]
        [InlineData("/LogRecords2/2026/10/21/a.parquet")]
        [InlineData("LogRecords2/../_publisher/marker.json")]
        [InlineData("LogRecords2/./a.parquet")]
        [InlineData("LogRecords2//a.parquet")]
        [InlineData("LogRecords2\\2026\\a.parquet")]
        [InlineData("LogRecords2/2026/a b.parquet")]
        [InlineData("_publisher/a.parquet")]
        [InlineData("_PUBLISHER/marker.json")]
        public async Task APathOutsideTheTablesFolders_IsRefused(string path)
        {
            var file = LocalFile("PAR1 x PAR1");
            await Assert.ThrowsAsync<ArgumentException>(() => Destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token));
            await Assert.ThrowsAsync<ArgumentException>(() => Destination.GetFileAsync(path, Token));
            await Assert.ThrowsAsync<ArgumentException>(() => Destination.AnnounceFileAsync(path, file.Checksums, Token));
        }

        [Fact]
        public async Task ACreateThatCommittedAlthoughTheCallerSawAnError_EndsWithOneFile()
        {
            Assert.SkipUnless(CanInjectFaults, "This store can't inject faults.");
            var path = NewDataPath();
            var file = LocalFile("PAR1 committed, then the connection dropped PAR1");
            InjectAmbiguousCreate(path);

            CreateFileResult result;
            try
            {
                result = await Destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token);
            }
            catch (DestinationException exception)
            {
                Assert.False(exception.IsPermanent);
                // The caller's retry, at the next cycle.
                result = await Destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token);
            }
            Assert.True(result.HoldsFile(file.Checksums));
            var state = await Destination.GetFileAsync(path, Token);
            Assert.True(state.Checksum.Matches(file.Checksums));
            Assert.Equal(0, await Destination.DeleteLeftoverTemporaryFilesAsync(Token));
        }

        [Fact]
        public async Task ATransientFailure_IsRetriedOrReportedAsTransient()
        {
            Assert.SkipUnless(CanInjectFaults, "This store can't inject faults.");
            var path = NewDataPath();
            var file = LocalFile("PAR1 after a hiccup PAR1");
            InjectTransientFailure();

            CreateFileResult result;
            try
            {
                result = await Destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token);
            }
            catch (DestinationException exception)
            {
                Assert.False(exception.IsPermanent);
                result = await Destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token);
            }
            Assert.Equal(CreateFileOutcome.Created, result.Outcome);
        }

        [Fact]
        public async Task ARefusedWrite_IsReportedAsPermanent()
        {
            Assert.SkipUnless(CanInjectFaults, "This store can't inject faults.");
            var file = LocalFile("PAR1 never written PAR1");
            InjectAccessDenied();

            var exception = await Assert.ThrowsAsync<DestinationException>(() => Destination.CreateFileIfAbsentAsync(NewDataPath(), file.Path, file.Checksums, Token));
            Assert.True(exception.IsPermanent);
        }

        [Fact]
        public async Task NothingIsDeletedOrOverwritten_ButTheMarker()
        {
            var path = NewDataPath();
            var first = LocalFile("PAR1 one PAR1");
            var second = LocalFile("PAR1 two PAR1");
            await Destination.CreateFileIfAbsentAsync(path, first.Path, first.Checksums, Token);
            await Destination.CreateFileIfAbsentAsync(path, second.Path, second.Checksums, Token);
            await Destination.CreateFileIfAbsentAsync(path, first.Path, first.Checksums, Token);
            await Destination.AnnounceFileAsync(path, first.Checksums, Token);
            await Destination.AnnounceFileAsync(path, second.Checksums, Token);
            var version = await Destination.CreateMarkerAsync(Encoding.UTF8.GetBytes("{\"version\":1}"), Token);
            await Destination.ReplaceMarkerAsync(Encoding.UTF8.GetBytes("{\"version\":2}"), version, Token);
            await Destination.DeleteLeftoverTemporaryFilesAsync(Token);

            Assert.True((await Destination.GetFileAsync(path, Token)).Checksum.Matches(first.Checksums));
            Assert.SkipUnless(Mutations.HasValue, "This store can't list its mutations.");
            Assert.Empty(Mutations.Value.Deleted);
            Assert.Equal([DestinationPaths.MarkerPath], Mutations.Value.Replaced.Distinct());
        }

        [Fact]
        public async Task TheProbeSucceeds_AndAfterPublishingNoTemporaryFileIsLeft()
        {
            await Destination.ProbeAsync(Token);
            var file = LocalFile("PAR1 probe then publish PAR1");
            await Destination.CreateFileIfAbsentAsync(NewDataPath(), file.Path, file.Checksums, Token);
            Assert.Equal(0, await Destination.DeleteLeftoverTemporaryFilesAsync(Token));
            Assert.False(string.IsNullOrWhiteSpace(Destination.Description));
        }
    }
}
