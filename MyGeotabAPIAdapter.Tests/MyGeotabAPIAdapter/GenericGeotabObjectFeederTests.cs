using Geotab.Checkmate.ObjectModel;
using Moq;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Exceptions;
using MyGeotabAPIAdapter.Helpers;
using MyGeotabAPIAdapter.MyGeotabAPI;
using NLog;
using NLog.Config;
using NLog.Targets;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Runs <see cref="GenericGeotabObjectFeederTests"/> on its own, because some of its tests change NLog's global
    /// configuration to capture the feeder's warnings.
    /// </summary>
    [CollectionDefinition(nameof(GenericGeotabObjectFeederTestCollection), DisableParallelization = true)]
    public class GenericGeotabObjectFeederTestCollection
    {
    }

    /// <summary>
    /// Tests covering where <see cref="GenericGeotabObjectFeeder{T}"/> resumes its data feed after a rollback -
    /// specifically a rollback that happens before any feed version has been committed to the adapter database, which
    /// must not skip any data.
    /// </summary>
    [Collection(nameof(GenericGeotabObjectFeederTestCollection))]
    public class GenericGeotabObjectFeederTests
    {
        const int TestFeedPollingIntervalSeconds = 60;
        const int TestFeedResultsLimit = 5000;
        static readonly DateTime TestFeedStartSpecificTimeUtc = new(2023, 7, 8, 0, 0, 0, DateTimeKind.Utc);

        /// <summary>
        /// A GetFeed call made by the feeder under test: by version (<paramref name="FromVersion"/>) or by date
        /// (<paramref name="FromDate"/>).
        /// </summary>
        sealed record GetFeedCall(bool ByVersion, long? FromVersion, DateTime? FromDate)
        {
            // Show null explicitly, and dates to the tick, so that assertion failures are unambiguous.
            public override string ToString() => ByVersion
                ? $"GetFeed(fromVersion: {FromVersion?.ToString() ?? "null"})"
                : $"GetFeed(fromDate: {FromDate?.ToString("O") ?? "null"})";
        }

        static FeedResult<DVIRLog> BuildFeedResult(long? toVersion, int recordCount, int firstIdNumber)
        {
            var data = new List<DVIRLog>();
            for (var i = 0; i < recordCount; i++)
            {
                data.Add(new DVIRLog { Id = Id.Create($"b{firstIdNumber + i}") });
            }
            return new FeedResult<DVIRLog> { Data = data, ToVersion = toVersion };
        }

        /// <summary>
        /// Creates and initializes a feeder that records each GetFeed call in <paramref name="getFeedCalls"/> and answers
        /// the calls, in order, with <paramref name="responses"/>, each of which returns a batch or throws. Once the
        /// responses are exhausted, further calls return an empty batch.
        /// </summary>
        static async Task<GenericGeotabObjectFeeder<DVIRLog>> CreateInitializedFeederAsync(FeedStartOption feedStartOption,
            long? savedFeedVersion, IEnumerable<Func<FeedResult<DVIRLog>>> responses, List<GetFeedCall> getFeedCalls)
        {
            var adapterConfiguration = new Mock<IAdapterConfiguration>();
            adapterConfiguration.Setup(configuration => configuration.FeedStartOption).Returns(feedStartOption);
            adapterConfiguration.Setup(configuration => configuration.FeedStartSpecificTimeUTC).Returns(TestFeedStartSpecificTimeUtc);
            adapterConfiguration.Setup(configuration => configuration.TimeoutSecondsForMyGeotabTasks).Returns(30);

            // Always report intervals as elapsed so that tests do not incur real delays.
            var dateTimeHelper = new Mock<IDateTimeHelper>();
            dateTimeHelper
                .Setup(helper => helper.TimeIntervalHasElapsed(It.IsAny<DateTime>(), It.IsAny<DateTimeIntervalType>(), It.IsAny<int>()))
                .Returns(true);

            var remainingResponses = new Queue<Func<FeedResult<DVIRLog>>>(responses);
            FeedResult<DVIRLog> NextResponse() => remainingResponses.Count > 0
                ? remainingResponses.Dequeue()()
                : BuildFeedResult(long.MaxValue, 0, 0);

            var apiHelper = new Mock<IMyGeotabAPIHelper>();
            apiHelper
                .Setup(helper => helper.GetFeedAsync<DVIRLog>(It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .Callback<long?, int, int, CancellationToken>((fromVersion, _, _, _) => getFeedCalls.Add(new GetFeedCall(true, fromVersion, null)))
                .ReturnsAsync(() => NextResponse());
            apiHelper
                .Setup(helper => helper.GetFeedAsync<DVIRLog>(It.IsAny<DateTime?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .Callback<DateTime?, int, int, CancellationToken>((fromDate, _, _, _) => getFeedCalls.Add(new GetFeedCall(false, null, fromDate)))
                .ReturnsAsync(() => NextResponse());

            var feeder = new GenericGeotabObjectFeeder<DVIRLog>(adapterConfiguration.Object, dateTimeHelper.Object, apiHelper.Object, Mock.Of<IAdapterStopTokens>());
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            await feeder.InitializeAsync(cancellationTokenSource, TestFeedPollingIntervalSeconds, TestFeedResultsLimit, savedFeedVersion);
            return feeder;
        }

        /// <summary>
        /// Waits until <see cref="DateTime.UtcNow"/> has moved past <paramref name="dateTimeUtc"/>, so that a feeder that
        /// wrongly takes a new "now" as its start time is detected.
        /// </summary>
        static void WaitForClockToPass(DateTime dateTimeUtc) => SpinWait.SpinUntil(() => DateTime.UtcNow > dateTimeUtc);

        /// <summary>
        /// Asserts that <paramref name="getFeedCall"/> started a CurrentTime feed at the current time - between
        /// <paramref name="notBeforeUtc"/> and <paramref name="notAfterUtc"/> - rather than at the configured specific time,
        /// and returns that start time.
        /// </summary>
        static DateTime AssertStartedAtCurrentTime(GetFeedCall getFeedCall, DateTime notBeforeUtc, DateTime notAfterUtc)
        {
            Assert.False(getFeedCall.ByVersion);
            Assert.InRange(getFeedCall.FromDate.Value, notBeforeUtc, notAfterUtc);
            return getFeedCall.FromDate.Value;
        }

        /// <summary>
        /// After a fresh install or a database clear, no feed version has been committed. If the first batch then fails to
        /// persist, or connectivity is lost and restored, the processor rolls the feeder back to the saved value: null (or 0
        /// if it was reset manually). The feed must restart from version 0, as it does at startup. A GetFeed call without a
        /// fromVersion would make MyGeotab start at its current version and skip the feed's entire history.
        /// </summary>
        [Theory(Timeout = 30000)]
        [InlineData(null)]
        [InlineData(0L)]
        public async Task Rollback_NothingCommitted_FeedVersionStart_RestartsFromVersionZero(long? savedFeedVersion)
        {
            var getFeedCalls = new List<GetFeedCall>();
            var responses = new Func<FeedResult<DVIRLog>>[] { () => BuildFeedResult(100, 3, 1) };
            var feeder = await CreateInitializedFeederAsync(FeedStartOption.FeedVersion, savedFeedVersion, responses, getFeedCalls);
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

            await feeder.GetFeedDataBatchAsync(cancellationTokenSource);
            // The batch fails to persist, so the processor rolls back to the saved value.
            feeder.Rollback(savedFeedVersion);
            // The next poll must not wait for the polling interval.
            Assert.Equal(DateTime.MinValue, feeder.LastFeedRetrievalTimeUtc);
            await feeder.GetFeedDataBatchAsync(cancellationTokenSource);

            Assert.Equal(2, getFeedCalls.Count);
            Assert.Equal(new GetFeedCall(true, 0, null), getFeedCalls[0]);
            Assert.Equal(new GetFeedCall(true, 0, null), getFeedCalls[1]);
        }

        /// <summary>
        /// A negative saved feed version can only come from a manual edit. A rollback treats it as InitializeAsync does: the
        /// feed is requested from that version, both at startup and after the rollback.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task Rollback_NegativeSavedFeedVersion_FeedVersionStart_RequestsFromItAsAtStartup()
        {
            var getFeedCalls = new List<GetFeedCall>();
            var responses = new Func<FeedResult<DVIRLog>>[] { () => BuildFeedResult(100, 3, 1) };
            var feeder = await CreateInitializedFeederAsync(FeedStartOption.FeedVersion, -1, responses, getFeedCalls);
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

            await feeder.GetFeedDataBatchAsync(cancellationTokenSource);
            // The batch fails to persist, so the processor rolls back to the saved value.
            feeder.Rollback(-1);
            await feeder.GetFeedDataBatchAsync(cancellationTokenSource);

            Assert.Equal(2, getFeedCalls.Count);
            Assert.Equal(new GetFeedCall(true, -1, null), getFeedCalls[0]);
            Assert.Equal(new GetFeedCall(true, -1, null), getFeedCalls[1]);
        }

        /// <summary>
        /// With a CurrentTime start, a rollback before any feed version has been committed must restart the feed from the
        /// original start time. Taking a new "now" would skip the records generated in between.
        /// </summary>
        [Theory(Timeout = 30000)]
        [InlineData(null)]
        [InlineData(0L)]
        [InlineData(-1L)]
        public async Task Rollback_NothingCommitted_CurrentTimeStart_RestartsFromOriginalStartTime(long? savedFeedVersion)
        {
            var getFeedCalls = new List<GetFeedCall>();
            var responses = new Func<FeedResult<DVIRLog>>[] { () => BuildFeedResult(100, 3, 1) };
            var feeder = await CreateInitializedFeederAsync(FeedStartOption.CurrentTime, savedFeedVersion, responses, getFeedCalls);
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

            var notBeforeUtc = DateTime.UtcNow;
            await feeder.GetFeedDataBatchAsync(cancellationTokenSource);
            var originalStartTimeUtc = AssertStartedAtCurrentTime(getFeedCalls[0], notBeforeUtc, DateTime.UtcNow);
            WaitForClockToPass(originalStartTimeUtc);
            // The batch fails to persist, so the processor rolls back to the saved value.
            feeder.Rollback(savedFeedVersion);
            await feeder.GetFeedDataBatchAsync(cancellationTokenSource);

            Assert.Equal(2, getFeedCalls.Count);
            Assert.Equal(new GetFeedCall(false, null, originalStartTimeUtc), getFeedCalls[1]);
        }

        /// <summary>
        /// With a CurrentTime start, the start time must be taken only once. If the first GetFeed call fails (here because
        /// connectivity is lost), the retry that follows the rollback must use the same start time.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task GetFeedDataBatchAsync_CurrentTimeStart_FirstAttemptFails_RetryUsesOriginalStartTime()
        {
            var getFeedCalls = new List<GetFeedCall>();
            var responses = new Func<FeedResult<DVIRLog>>[]
            {
                () => throw new MyGeotabConnectionException("Simulated loss of connectivity."),
                () => BuildFeedResult(100, 3, 1)
            };
            var feeder = await CreateInitializedFeederAsync(FeedStartOption.CurrentTime, null, responses, getFeedCalls);
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

            var notBeforeUtc = DateTime.UtcNow;
            await Assert.ThrowsAsync<MyGeotabConnectionException>(() => feeder.GetFeedDataBatchAsync(cancellationTokenSource));
            var originalStartTimeUtc = AssertStartedAtCurrentTime(getFeedCalls[0], notBeforeUtc, DateTime.UtcNow);
            WaitForClockToPass(originalStartTimeUtc);
            // When connectivity is restored, the processor rolls back to the saved value: null.
            feeder.Rollback(null);
            await feeder.GetFeedDataBatchAsync(cancellationTokenSource);

            Assert.Equal(2, getFeedCalls.Count);
            Assert.Equal(new GetFeedCall(false, null, originalStartTimeUtc), getFeedCalls[1]);
        }

        /// <summary>
        /// With a SpecificTime start, a rollback before any feed version has been committed must restart the feed from the
        /// configured time.
        /// </summary>
        [Theory(Timeout = 30000)]
        [InlineData(null)]
        [InlineData(0L)]
        [InlineData(-1L)]
        public async Task Rollback_NothingCommitted_SpecificTimeStart_RestartsFromConfiguredTime(long? savedFeedVersion)
        {
            var getFeedCalls = new List<GetFeedCall>();
            var responses = new Func<FeedResult<DVIRLog>>[] { () => BuildFeedResult(100, 3, 1) };
            var feeder = await CreateInitializedFeederAsync(FeedStartOption.SpecificTime, savedFeedVersion, responses, getFeedCalls);
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

            await feeder.GetFeedDataBatchAsync(cancellationTokenSource);
            // The batch fails to persist, so the processor rolls back to the saved value.
            feeder.Rollback(savedFeedVersion);
            await feeder.GetFeedDataBatchAsync(cancellationTokenSource);

            Assert.Equal(2, getFeedCalls.Count);
            Assert.Equal(new GetFeedCall(false, null, TestFeedStartSpecificTimeUtc), getFeedCalls[0]);
            Assert.Equal(new GetFeedCall(false, null, TestFeedStartSpecificTimeUtc), getFeedCalls[1]);
        }

        /// <summary>
        /// Once a feed version has been committed, a rollback must resume from that version, whatever the configured start
        /// option.
        /// </summary>
        [Theory(Timeout = 30000)]
        [InlineData(FeedStartOption.CurrentTime)]
        [InlineData(FeedStartOption.SpecificTime)]
        [InlineData(FeedStartOption.FeedVersion)]
        public async Task Rollback_FeedVersionCommitted_ResumesFromCommittedVersion(FeedStartOption feedStartOption)
        {
            var getFeedCalls = new List<GetFeedCall>();
            var responses = new Func<FeedResult<DVIRLog>>[]
            {
                () => BuildFeedResult(100, 3, 1),
                () => BuildFeedResult(200, 3, 4)
            };
            var feeder = await CreateInitializedFeederAsync(feedStartOption, null, responses, getFeedCalls);
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

            // The first batch is committed with its version (100). The second batch fails to persist.
            await feeder.GetFeedDataBatchAsync(cancellationTokenSource);
            await feeder.GetFeedDataBatchAsync(cancellationTokenSource);
            feeder.Rollback(100);
            // The next poll must not wait for the polling interval.
            Assert.Equal(DateTime.MinValue, feeder.LastFeedRetrievalTimeUtc);
            await feeder.GetFeedDataBatchAsync(cancellationTokenSource);

            Assert.Equal(3, getFeedCalls.Count);
            Assert.Equal(new GetFeedCall(true, 100, null), getFeedCalls[1]);
            Assert.Equal(new GetFeedCall(true, 100, null), getFeedCalls[2]);
        }

        /// <summary>
        /// A feeder initialized with a committed feed version resumes from that version, whatever the configured start
        /// option, and a rollback to it resumes from it again.
        /// </summary>
        [Theory(Timeout = 30000)]
        [InlineData(FeedStartOption.CurrentTime)]
        [InlineData(FeedStartOption.SpecificTime)]
        [InlineData(FeedStartOption.FeedVersion)]
        public async Task Rollback_FeedVersionCommittedBeforeStart_ResumesFromCommittedVersion(FeedStartOption feedStartOption)
        {
            var getFeedCalls = new List<GetFeedCall>();
            var responses = new Func<FeedResult<DVIRLog>>[] { () => BuildFeedResult(600, 3, 1) };
            var feeder = await CreateInitializedFeederAsync(feedStartOption, 500, responses, getFeedCalls);
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

            await feeder.GetFeedDataBatchAsync(cancellationTokenSource);
            // The batch fails to persist, so the processor rolls back to the saved value.
            feeder.Rollback(500);
            await feeder.GetFeedDataBatchAsync(cancellationTokenSource);

            Assert.Equal(2, getFeedCalls.Count);
            Assert.Equal(new GetFeedCall(true, 500, null), getFeedCalls[0]);
            Assert.Equal(new GetFeedCall(true, 500, null), getFeedCalls[1]);
        }

        /// <summary>
        /// If GetFeed is ever about to be called without a fromVersion (here because MyGeotab returned a batch without a
        /// toVersion), a warning must be logged: MyGeotab would start the feed at its current version, and any data not yet
        /// retrieved would be skipped.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task GetFeedDataBatchAsync_FromVersionWouldBeNull_LogsWarning()
        {
            using var warningCapture = new FeederWarningCapture();
            var getFeedCalls = new List<GetFeedCall>();
            var responses = new Func<FeedResult<DVIRLog>>[] { () => BuildFeedResult(null, 3, 1) };
            var feeder = await CreateInitializedFeederAsync(FeedStartOption.FeedVersion, null, responses, getFeedCalls);
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

            await feeder.GetFeedDataBatchAsync(cancellationTokenSource);
            Assert.Empty(warningCapture.Warnings);
            await feeder.GetFeedDataBatchAsync(cancellationTokenSource);

            Assert.Equal(new GetFeedCall(true, null, null), getFeedCalls[1]);
            var warning = Assert.Single(warningCapture.Warnings);
            Assert.Contains(nameof(DVIRLog), warning);
            Assert.Contains("fromVersion", warning);
        }

        /// <summary>
        /// Normal polling, including a rollback before any feed version has been committed, must not log the warning,
        /// whatever the configured start option.
        /// </summary>
        [Theory(Timeout = 30000)]
        [InlineData(FeedStartOption.CurrentTime)]
        [InlineData(FeedStartOption.SpecificTime)]
        [InlineData(FeedStartOption.FeedVersion)]
        public async Task GetFeedDataBatchAsync_NormalPollingAndRollback_DoesNotLogWarning(FeedStartOption feedStartOption)
        {
            using var warningCapture = new FeederWarningCapture();
            var getFeedCalls = new List<GetFeedCall>();
            var responses = new Func<FeedResult<DVIRLog>>[]
            {
                () => BuildFeedResult(100, 3, 1),
                () => BuildFeedResult(200, 3, 4)
            };
            var feeder = await CreateInitializedFeederAsync(feedStartOption, null, responses, getFeedCalls);
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

            await feeder.GetFeedDataBatchAsync(cancellationTokenSource);
            await feeder.GetFeedDataBatchAsync(cancellationTokenSource);
            feeder.Rollback(null);
            await feeder.GetFeedDataBatchAsync(cancellationTokenSource);

            Assert.Equal(3, getFeedCalls.Count);
            Assert.Empty(warningCapture.Warnings);
        }

        /// <summary>
        /// Captures the warnings logged by <see cref="GenericGeotabObjectFeeder{T}"/> instances until disposed.
        /// </summary>
        sealed class FeederWarningCapture : IDisposable
        {
            readonly LoggingConfiguration configuration;
            readonly LoggingRule rule;
            readonly MemoryTarget target;

            public FeederWarningCapture()
            {
                target = new MemoryTarget($"{nameof(FeederWarningCapture)}{Guid.NewGuid():N}") { Layout = "${message}" };
                rule = new LoggingRule($"*{nameof(GenericGeotabObjectFeeder<DVIRLog>)}*", LogLevel.Warn, LogLevel.Warn, target);
                configuration = LogManager.Configuration ?? new LoggingConfiguration();
                configuration.AddTarget(target);
                // Insert the rule first, so that no final rule in the existing configuration can stop it from seeing a warning.
                configuration.LoggingRules.Insert(0, rule);
                LogManager.Configuration = configuration;
            }

            public IList<string> Warnings => target.Logs;

            public void Dispose()
            {
                configuration.LoggingRules.Remove(rule);
                configuration.RemoveTarget(target.Name);
                LogManager.Configuration = configuration;
            }
        }
    }
}
