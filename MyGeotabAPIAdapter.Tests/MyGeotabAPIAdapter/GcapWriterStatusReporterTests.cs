using Moq;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Unit tests for <see cref="GcapWriterStatusReporter"/>: what each writer service's start records, which services'
    /// tracking writes are announced, and that the heartbeat and the clean stop never throw.
    /// </summary>
    public class GcapWriterStatusReporterTests
    {
        const string ThisMachineName = "ADAPTER-HOST-2";

        static GcapWriterStatusReporter CreateReporter(Func<bool> enableBatchManifest, Mock<IGcapWriterStatusStore> store)
        {
            var configuration = new Mock<IAdapterConfiguration>();
            configuration.Setup(adapterConfiguration => adapterConfiguration.EnableBatchManifest).Returns(enableBatchManifest);
            var environment = new Mock<IAdapterEnvironment<DbOServiceTracking2>>();
            environment.Setup(adapterEnvironment => adapterEnvironment.AdapterMachineName).Returns(ThisMachineName);
            environment.Setup(adapterEnvironment => adapterEnvironment.AdapterVersion).Returns(new Version(5, 3, 0, 0));
            return new GcapWriterStatusReporter(configuration.Object, environment.Object, Mock.Of<IExceptionHelper>(), store.Object);
        }

        static Mock<IGcapWriterStatusStore> CreateStore(int writerGapCount = 0)
        {
            var store = new Mock<IGcapWriterStatusStore>();
            store
                .Setup(writerStatusStore => writerStatusStore.RecordStartAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(writerGapCount);
            return store;
        }

        [Fact]
        public async Task RecordServiceStartAsync_RecordsThisCopyWithTheServicesEnableFlagAndEveryTableItWrites()
        {
            var store = CreateStore(writerGapCount: 3);
            var reporter = CreateReporter(() => true, store);

            await reporter.RecordServiceStartAsync(AdapterService.DVIRLogProcessor2, false);

            store.Verify(writerStatusStore => writerStatusStore.RecordStartAsync("DVIRLogProcessor2", ThisMachineName, "5.3.0.0", false,
                It.Is<IReadOnlyCollection<string>>(tableNames => tableNames.SequenceEqual(new[] { "DVIRLogs2", "DVIRDefects2", "DVIRDefectRemarks2" })), It.IsAny<CancellationToken>()), Times.Once);
            Assert.Equal(new[] { "DVIRLogProcessor2" }, reporter.RegisteredServiceIds);
        }

        [Fact]
        public async Task RecordServiceStartAsync_ForTheMaintenanceService_RecordsNoTables()
        {
            var store = CreateStore();
            var reporter = CreateReporter(() => true, store);

            await reporter.RecordServiceStartAsync(AdapterService.DatabaseMaintenanceService2, true);

            store.Verify(writerStatusStore => writerStatusStore.RecordStartAsync("DatabaseMaintenanceService2", ThisMachineName, "5.3.0.0", true,
                It.Is<IReadOnlyCollection<string>>(tableNames => tableNames.Count == 0), It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public async Task RecordServiceStartAsync_WhenTheStartCantBeRecorded_RethrowsAndLeavesTheServiceUnregistered()
        {
            var store = new Mock<IGcapWriterStatusStore>();
            store
                .Setup(writerStatusStore => writerStatusStore.RecordStartAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("permission denied for table WriterStatus"));
            var reporter = CreateReporter(() => true, store);

            await Assert.ThrowsAsync<InvalidOperationException>(() => reporter.RecordServiceStartAsync(AdapterService.TripProcessor2, true));

            Assert.Empty(reporter.RegisteredServiceIds);
            Assert.False(reporter.AnnouncesTrackingWritesOf("TripProcessor2"));
        }

        [Fact]
        public async Task AnnouncesTrackingWritesOf_NeedsTheSwitchOnAndARecordedStart()
        {
            var switchedOn = true;
            var reporter = CreateReporter(() => switchedOn, CreateStore());

            Assert.False(reporter.AnnouncesTrackingWritesOf("TripProcessor2"));

            await reporter.RecordServiceStartAsync(AdapterService.TripProcessor2, true);
            Assert.True(reporter.AnnouncesTrackingWritesOf("TripProcessor2"));
            Assert.False(reporter.AnnouncesTrackingWritesOf("UserProcessor2"));

            switchedOn = false;
            Assert.False(reporter.AnnouncesTrackingWritesOf("TripProcessor2"));
        }

        [Fact]
        public async Task AnnounceTrackingWriteAsync_AnnouncesForThisCopy_AndAMissingRowDoesNotFailTheWrite()
        {
            var store = new Mock<IGcapWriterStatusStore>();
            store
                .Setup(writerStatusStore => writerStatusStore.AnnounceTrackingWriteAsync(It.IsAny<IDatabaseUnitOfWorkContext>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(0);
            var reporter = CreateReporter(() => true, store);
            var context = Mock.Of<IDatabaseUnitOfWorkContext>();

            await reporter.AnnounceTrackingWriteAsync(context, "TripProcessor2", 17);
            await reporter.AnnounceTrackingWriteAsync(context, "TripProcessor2", 17);

            store.Verify(writerStatusStore => writerStatusStore.AnnounceTrackingWriteAsync(context, "TripProcessor2", ThisMachineName, 17, It.IsAny<CancellationToken>()), Times.Exactly(2));
        }

        [Fact]
        public async Task RefreshHeartbeatsAsync_WithNoServiceRegistered_TouchesNothing()
        {
            var store = new Mock<IGcapWriterStatusStore>(MockBehavior.Strict);
            var reporter = CreateReporter(() => true, store);

            await reporter.RefreshHeartbeatsAsync(TestContext.Current.CancellationToken);
            await reporter.MarkStoppedAsync();

            store.VerifyNoOtherCalls();
        }

        [Fact]
        public async Task RefreshHeartbeatsAsync_RefreshesTheServicesRegisteredInThisCopy()
        {
            var store = CreateStore();
            var reporter = CreateReporter(() => true, store);
            await reporter.RecordServiceStartAsync(AdapterService.TripProcessor2, true);
            await reporter.RecordServiceStartAsync(AdapterService.DatabaseMaintenanceService2, true);

            await reporter.RefreshHeartbeatsAsync(TestContext.Current.CancellationToken);

            store.Verify(writerStatusStore => writerStatusStore.RefreshHeartbeatsAsync(ThisMachineName,
                It.Is<IReadOnlyCollection<string>>(serviceIds => serviceIds.SequenceEqual(new[] { "DatabaseMaintenanceService2", "TripProcessor2" })), TestContext.Current.CancellationToken), Times.Once);
        }

        [Fact]
        public async Task RefreshHeartbeatsAsync_AndMarkStoppedAsync_WhenTheyFail_LogAndReturn()
        {
            var store = CreateStore();
            store
                .Setup(writerStatusStore => writerStatusStore.RefreshHeartbeatsAsync(It.IsAny<string>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("connection refused"));
            store
                .Setup(writerStatusStore => writerStatusStore.MarkStoppedAsync(It.IsAny<string>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("connection refused"));
            var reporter = CreateReporter(() => true, store);
            await reporter.RecordServiceStartAsync(AdapterService.TripProcessor2, true);

            await reporter.RefreshHeartbeatsAsync(TestContext.Current.CancellationToken);
            await reporter.MarkStoppedAsync();

            store.Verify(writerStatusStore => writerStatusStore.MarkStoppedAsync(ThisMachineName,
                It.Is<IReadOnlyCollection<string>>(serviceIds => serviceIds.SequenceEqual(new[] { "TripProcessor2" })), It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public async Task RefreshHeartbeatsAsync_WhenItsTokenIsCancelled_Rethrows()
        {
            using var cancellationTokenSource = new CancellationTokenSource();
            var store = CreateStore();
            store
                .Setup(writerStatusStore => writerStatusStore.RefreshHeartbeatsAsync(It.IsAny<string>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
                .Returns(async () =>
                {
                    await cancellationTokenSource.CancelAsync();
                    cancellationTokenSource.Token.ThrowIfCancellationRequested();
                    return 0;
                });
            var reporter = CreateReporter(() => true, store);
            await reporter.RecordServiceStartAsync(AdapterService.TripProcessor2, true);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reporter.RefreshHeartbeatsAsync(cancellationTokenSource.Token));
        }
    }
}
