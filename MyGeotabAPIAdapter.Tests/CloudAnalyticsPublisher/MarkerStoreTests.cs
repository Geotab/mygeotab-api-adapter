using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The marker store on each destination: a create only where there's no marker, a swap only from the version read,
    /// each write with a new write id, a raised version and this publisher's stamp; a write whose response was lost and
    /// whose retry then met it counts as done; another writer's change stops the publisher.
    /// </summary>
    public sealed class MarkerStoreTests : IDisposable
    {
        const string PublisherVersion = "5.3.0.0";
        readonly string localRoot = Path.Combine(Path.GetTempPath(), "gcap-marker-tests", Guid.NewGuid().ToString("N"));
        readonly ObservableTimeProvider clock = new();

        static CancellationToken Token => TestContext.Current.CancellationToken;

        public void Dispose()
        {
            if (Directory.Exists(localRoot))
            {
                Directory.Delete(localRoot, recursive: true);
            }
        }

        public static TheoryData<string> Destinations => new("Local", "S3", "AdlsGen2");

        sealed class Target
        {
            public IDestination Destination { get; init; }
            public FakeS3 S3 { get; init; }
            public FakeAdlsGen2 Adls { get; init; }
        }

        Target Create(string kind) => kind switch
        {
            "Local" => new Target { Destination = new LocalDestination(localRoot, LocalFileSystems.ForCurrentPlatform(), TimeProvider.System) },
            "S3" => CreateS3(),
            "AdlsGen2" => CreateAdls(),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

        static Target CreateS3()
        {
            var store = new FakeS3("amzn-s3-demo-gcap-marker-tests", "us-east-2");
            return new Target { Destination = new S3Destination(store.Client(), store.Bucket, "geotab/analytics", TimeProvider.System), S3 = store };
        }

        static Target CreateAdls()
        {
            var store = new FakeAdlsGen2("gcapfakeaccount", "analytics");
            return new Target { Destination = store.Destination("geotab/analytics"), Adls = store };
        }

        MarkerStore Store(IDestination destination, string version = PublisherVersion) => new(destination, version, clock);

        static MarkerContent Fresh() => MarkerContentTests.Sample() with { AnnouncedCycleId = null, AnnouncedLogNumber = null };

        [Theory]
        [MemberData(nameof(Destinations))]
        public async Task CreateThenSwap_EachWriteHasANewWriteId_ARaisedVersion_AndThisPublishersStamp(string kind)
        {
            var target = Create(kind);
            var store = Store(target.Destination);
            Assert.Null(await store.ReadAsync(Token));

            var created = await store.CreateAsync(Fresh() with { WriteId = "ffffffffffffffffffffffffffffffff", Version = 99, PublisherVersion = "1.0.0.0" }, Token);
            Assert.Equal(1, created.Content.Version);
            Assert.NotEqual("ffffffffffffffffffffffffffffffff", created.Content.WriteId);
            Assert.Equal(PublisherVersion, created.Content.PublisherVersion);
            Assert.Equal(clock.GetUtcNow().UtcDateTime, created.Content.UpdatedUtc);

            var read = await store.ReadAsync(Token);
            Assert.Equal(created.Content.ToBytes(), read.Content.ToBytes());
            Assert.Equal(created.StoreVersion, read.StoreVersion);

            clock.Advance(TimeSpan.FromMinutes(1));
            var swapped = await store.SwapAsync(read, read.Content with { LogNumber = 42, CycleNumber = 41, CycleId = Guid.NewGuid() }, Token);
            Assert.Equal(2, swapped.Content.Version);
            Assert.NotEqual(created.Content.WriteId, swapped.Content.WriteId);
            Assert.NotEqual(created.StoreVersion, swapped.StoreVersion);
            Assert.Equal(clock.GetUtcNow().UtcDateTime, swapped.Content.UpdatedUtc);

            var reread = await store.ReadAsync(Token);
            Assert.Equal(42, reread.Content.LogNumber);
            Assert.Equal(swapped.Content.ToBytes(), reread.Content.ToBytes());
            Assert.Equal(swapped.StoreVersion, reread.StoreVersion);
        }

        [Theory]
        [MemberData(nameof(Destinations))]
        public async Task Create_WhereAnotherPublisherCreatedOneFirst_StopsAndKeepsTheirs(string kind)
        {
            var target = Create(kind);
            var first = await Store(target.Destination, "5.3.0.1").CreateAsync(Fresh(), Token);

            var exception = await Assert.ThrowsAsync<PublisherStopException>(() => Store(target.Destination).CreateAsync(Fresh(), Token));
            Assert.Contains("created the marker", exception.Message);
            Assert.Contains("written by publisher 5.3.0.1", exception.Message);
            Assert.IsType<MarkerConflictException>(exception.InnerException);

            var kept = await Store(target.Destination).ReadAsync(Token);
            Assert.Equal(first.Content.WriteId, kept.Content.WriteId);
        }

        [Theory]
        [MemberData(nameof(Destinations))]
        public async Task Swap_FromAStaleRead_StopsAndKeepsTheOtherWritersMarker(string kind)
        {
            var target = Create(kind);
            var store = Store(target.Destination);
            var created = await store.CreateAsync(Fresh(), Token);
            var other = await Store(target.Destination, "5.3.0.1").SwapAsync(created, created.Content with { LogNumber = 50, CycleNumber = 49, CycleId = Guid.NewGuid() }, Token);

            var exception = await Assert.ThrowsAsync<PublisherStopException>(() => store.SwapAsync(created, created.Content with { LogNumber = 42, CycleNumber = 41, CycleId = Guid.NewGuid() }, Token));
            Assert.Contains("expected its version 1", exception.Message);
            Assert.Contains("now version 2", exception.Message);

            var kept = await store.ReadAsync(Token);
            Assert.Equal(other.Content.WriteId, kept.Content.WriteId);
            Assert.Equal(50, kept.Content.LogNumber);
        }

        [Theory]
        [MemberData(nameof(Destinations))]
        public async Task AWriteThatCommitted_ThenMetAConflictOnARetry_CountsAsDone(string kind)
        {
            var target = Create(kind);
            var committing = new CommitThenConflictDestination(target.Destination);
            var store = Store(committing);

            committing.ConflictAfterCommit = true;
            var created = await store.CreateAsync(Fresh(), Token);
            Assert.Equal(1, committing.ConflictsRaised);
            Assert.Equal(1, created.Content.Version);

            var swapped = await store.SwapAsync(created, created.Content with { LogNumber = 42, CycleNumber = 41, CycleId = Guid.NewGuid() }, Token);
            Assert.Equal(2, committing.ConflictsRaised);
            Assert.Equal(2, swapped.Content.Version);

            // The versions returned are the store's own, so the next swap's condition holds.
            var next = await store.SwapAsync(swapped, swapped.Content with { LogNumber = 43, CycleNumber = 42, CycleId = Guid.NewGuid() }, Token);
            Assert.Equal(3, next.Content.Version);
            Assert.Equal(43, (await store.ReadAsync(Token)).Content.LogNumber);
        }

        [Fact]
        public async Task OnS3_ASwapWhoseResponseIsLost_IsRecognisedWhenTheSdksRetryMeetsIt()
        {
            var target = CreateS3();
            var store = Store(target.Destination);
            var created = await store.CreateAsync(Fresh(), Token);
            static bool IsMarkerPut(FakeS3Request request) => request.Method == "PUT" && request.Key.EndsWith(DestinationPaths.MarkerPath, StringComparison.Ordinal);
            target.S3.Inject(FakeS3Fault.DropAfterApplying, IsMarkerPut);
            target.S3.ClearRequests();

            var swapped = await store.SwapAsync(created, created.Content with { LogNumber = 42, CycleNumber = 41, CycleId = Guid.NewGuid() }, Token);
            Assert.Equal(2, swapped.Content.Version);
            Assert.Equal(swapped.Content.ToBytes(), (await store.ReadAsync(Token)).Content.ToBytes());
            // The first PUT committed and lost its response; the SDK's retry met it.
            Assert.Equal(2, target.S3.Requests.Count(IsMarkerPut));
        }

        [Fact]
        public async Task OnAdlsGen2_ASwapWhoseResponseIsLost_IsRecognisedWhenTheSdksRetryMeetsIt()
        {
            var target = CreateAdls();
            var store = Store(target.Destination);
            var created = await store.CreateAsync(Fresh(), Token);
            static bool IsMarkerPut(FakeAdlsRequest request) => request.Endpoint == "blob" && request.Method == "PUT" && request.Path.EndsWith(DestinationPaths.MarkerPath, StringComparison.Ordinal);
            target.Adls.Inject(FakeAdlsFault.DropAfterApplying, IsMarkerPut);
            target.Adls.ClearRequests();

            var swapped = await store.SwapAsync(created, created.Content with { LogNumber = 42, CycleNumber = 41, CycleId = Guid.NewGuid() }, Token);
            Assert.Equal(2, swapped.Content.Version);
            Assert.Equal(swapped.Content.ToBytes(), (await store.ReadAsync(Token)).Content.ToBytes());
            // The first Put Blob committed and lost its response; the SDK's retry met it.
            Assert.Equal(2, target.Adls.Requests.Count(IsMarkerPut));
        }

        [Theory]
        [MemberData(nameof(Destinations))]
        public async Task AConflictWhereTheMarkerCantBeReadAnyMore_Stops(string kind)
        {
            var target = Create(kind);
            var interfering = new CommitThenConflictDestination(target.Destination);
            var store = Store(interfering);
            var created = await store.CreateAsync(Fresh(), Token);

            // Someone replaces the marker with something else just before this swap.
            interfering.BeforeReplace = () => target.Destination.ReplaceMarkerAsync(Encoding.UTF8.GetBytes("{\"layout_version\":2}"), created.StoreVersion, Token);
            var exception = await Assert.ThrowsAsync<PublisherStopException>(() => store.SwapAsync(created, created.Content with { LogNumber = 42, CycleNumber = 41, CycleId = Guid.NewGuid() }, Token));
            Assert.Contains("can't be read", exception.Message);
            Assert.Contains("layout 1 only", exception.Message);
        }

        [Theory]
        [MemberData(nameof(Destinations))]
        public async Task Read_OfAMarkerThisReleaseCantRead_Throws(string kind)
        {
            var target = Create(kind);
            await target.Destination.CreateMarkerAsync(Encoding.UTF8.GetBytes("{\"layout_version\":1,\"source\":\"x\"}"), Token);
            var exception = await Assert.ThrowsAsync<MarkerFormatException>(() => Store(target.Destination).ReadAsync(Token));
            Assert.Contains("destination_id", exception.Message);
        }

        /// <summary>
        /// A destination that lets a marker write commit and then reports a conflict, as a store's retry does after the
        /// first attempt's response was lost; or that runs another writer's step just before a swap.
        /// </summary>
        sealed class CommitThenConflictDestination(IDestination inner) : IDestination
        {
            public bool ConflictAfterCommit { get; set; }

            public Func<Task> BeforeReplace { get; set; }

            public int ConflictsRaised { get; private set; }

            public string Description => inner.Description;

            public Task ProbeAsync(CancellationToken cancellationToken) => inner.ProbeAsync(cancellationToken);

            public Task<MarkerState> ReadMarkerAsync(CancellationToken cancellationToken) => inner.ReadMarkerAsync(cancellationToken);

            public async Task<string> CreateMarkerAsync(ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
            {
                var version = await inner.CreateMarkerAsync(content, cancellationToken);
                return ConflictAfterCommit ? throw Conflict() : version;
            }

            public async Task<string> ReplaceMarkerAsync(ReadOnlyMemory<byte> content, string expectedVersion, CancellationToken cancellationToken)
            {
                if (BeforeReplace != null)
                {
                    var step = BeforeReplace;
                    BeforeReplace = null;
                    await step();
                }
                var version = await inner.ReplaceMarkerAsync(content, expectedVersion, cancellationToken);
                return ConflictAfterCommit ? throw Conflict() : version;
            }

            MarkerConflictException Conflict()
            {
                ConflictsRaised++;
                return new MarkerConflictException("The retry found the marker at another version.");
            }

            public Task<DestinationFileState> GetFileAsync(string path, CancellationToken cancellationToken) => inner.GetFileAsync(path, cancellationToken);

            public Task<DestinationFileState> AnnounceFileAsync(string path, FileChecksums checksums, CancellationToken cancellationToken) => inner.AnnounceFileAsync(path, checksums, cancellationToken);

            public Task<CreateFileResult> CreateFileIfAbsentAsync(string path, string localFile, FileChecksums checksums, CancellationToken cancellationToken) => inner.CreateFileIfAbsentAsync(path, localFile, checksums, cancellationToken);

            public Task<int> DeleteLeftoverTemporaryFilesAsync(CancellationToken cancellationToken) => inner.DeleteLeftoverTemporaryFilesAsync(cancellationToken);
        }
    }
}
