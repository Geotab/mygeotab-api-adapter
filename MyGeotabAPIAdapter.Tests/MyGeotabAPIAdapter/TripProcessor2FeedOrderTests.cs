using Geotab.Checkmate.ObjectModel;
using Moq;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.GeotabObjectMappers;
using MyGeotabAPIAdapter.Helpers;
using MyGeotabAPIAdapter.MyGeotabAPI;
using MyGeotabAPIAdapter.Services;
using NLog;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Tests covering the order in which <see cref="TripProcessor2"/> maps and stages a batch of Trips. spMerge_stg_Trips2
    /// keeps, of the staged Trips with the same DeviceId + Start, the one staged last, so the batch must be staged in feed
    /// order. When MyGeotab recalculates a Trip, the feed returns its old version, deleted and under its old Id, and then its
    /// new version under a new Id; staged the other way round, the deleted version would win over the live one.
    /// </summary>
    public class TripProcessor2FeedOrderTests
    {
        const int PairCount = 200;
        const long FirstVersion = 9_000_000_000;

        /// <summary>
        /// A feed batch of recalculated Trips: for each Trip, its old version (deleted, under an Id it got long before) and
        /// then its new version (live, under a new, higher Id), with increasing Versions in feed order.
        /// </summary>
        static List<Trip> BuildRecalculatedTripsFeedBatch()
        {
            var random = new Random(7);
            var batch = new List<Trip>();
            long newIdNumber = 4_000_000_000;
            long version = FirstVersion;
            var start = new DateTime(2026, 6, 1, 8, 0, 0, DateTimeKind.Utc);
            for (var i = 0; i < PairCount; i++)
            {
                newIdNumber += random.Next(1, 50);
                var oldIdNumber = newIdNumber - random.Next(1_000, 5_000_000);
                var tripStart = start.AddMinutes(i * 30);
                var device = new Device { Id = Id.Create(1_000 + i % 10) };
                batch.Add(new Trip { Id = Id.Create(oldIdNumber), Device = device, Driver = UnknownDriver.Value, Start = tripStart, DeletedDateTime = tripStart.AddDays(1), Version = version++ });
                batch.Add(new Trip { Id = Id.Create(newIdNumber), Device = device, Driver = UnknownDriver.Value, Start = tripStart, Version = version++ });
            }
            return batch;
        }

        static async Task<GenericGeotabObjectFeeder<Trip>> CreateFeederWithBatchAsync(List<Trip> batch)
        {
            var adapterConfiguration = new Mock<IAdapterConfiguration>();
            adapterConfiguration.Setup(configuration => configuration.FeedStartOption).Returns(FeedStartOption.FeedVersion);
            adapterConfiguration.Setup(configuration => configuration.TimeoutSecondsForMyGeotabTasks).Returns(30);

            var dateTimeHelper = new Mock<IDateTimeHelper>();
            dateTimeHelper
                .Setup(helper => helper.TimeIntervalHasElapsed(It.IsAny<DateTime>(), It.IsAny<DateTimeIntervalType>(), It.IsAny<int>()))
                .Returns(true);

            var apiHelper = new Mock<IMyGeotabAPIHelper>();
            apiHelper
                .Setup(helper => helper.GetFeedAsync<Trip>(It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new FeedResult<Trip> { Data = batch, ToVersion = batch.Max(trip => trip.Version) });

            var feeder = new GenericGeotabObjectFeeder<Trip>(adapterConfiguration.Object, dateTimeHelper.Object, apiHelper.Object, Mock.Of<IAdapterStopTokens>());
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            await feeder.InitializeAsync(cancellationTokenSource, 60, 50000, 0);
            await feeder.GetFeedDataBatchAsync(cancellationTokenSource);
            return feeder;
        }

        /// <summary>
        /// The feeder returns a batch of recalculated Trips with many live versions ahead of their deleted ones;
        /// <see cref="TripProcessor2.OrderByFeedVersion"/> puts the batch back in feed order.
        /// </summary>
        [Fact]
        public async Task OrderByFeedVersion_FeederBatchOfRecalculatedTrips_RestoresFeedOrder()
        {
            var feedBatch = BuildRecalculatedTripsFeedBatch();
            var feeder = await CreateFeederWithBatchAsync(feedBatch);

            var fromFeeder = feeder.GetFeedResultDataValuesList();

            // The precondition: the feeder's own order puts the live version first for some of the Trips. Without it, this
            // test could not fail.
            var positions = fromFeeder.Select((trip, index) => (trip, index)).ToDictionary(entry => entry.trip.Id, entry => entry.index);
            var liveFirstCount = Enumerable.Range(0, PairCount)
                .Count(pair => positions[feedBatch[2 * pair + 1].Id] < positions[feedBatch[2 * pair].Id]);
            Assert.True(liveFirstCount > 0, "The feeder returned every Trip pair in feed order, so the test proves nothing.");

            var ordered = TripProcessor2.OrderByFeedVersion(fromFeeder);

            Assert.Equal(feedBatch.Select(trip => trip.Id), ordered.Select(trip => trip.Id));
        }

        /// <summary>
        /// <see cref="TripProcessor2.MapTripsToStaging"/>, the processor's map step, stages the feeder's batch in feed order:
        /// the staged entities follow the feed, and their RecordLastChangedUtc never decreases along it, so the live version
        /// of each recalculated Trip is staged after, and stamped no earlier than, its deleted version.
        /// </summary>
        [Fact]
        public async Task MapTripsToStaging_FeederBatchOfRecalculatedTrips_StagesInFeedOrder()
        {
            var feedBatch = BuildRecalculatedTripsFeedBatch();
            var feeder = await CreateFeederWithBatchAsync(feedBatch);
            var geotabIdConverter = new GeotabIdConverter(new MyGeotabAPIAdapter.Logging.ExceptionHelper());

            var staged = TripProcessor2.MapTripsToStaging(feeder.GetFeedResultDataValuesList(), geotabIdConverter,
                new GeotabTripDbStgTrip2ObjectMapper(), LogManager.GetCurrentClassLogger());

            Assert.Equal(feedBatch.Select(trip => trip.Id.ToString()), staged.Select(entity => entity.GeotabId));
            for (var i = 1; i < staged.Count; i++)
            {
                Assert.True(staged[i].RecordLastChangedUtc >= staged[i - 1].RecordLastChangedUtc,
                    $"Staged entity {i} ({staged[i].GeotabId}) is stamped earlier than entity {i - 1} ({staged[i - 1].GeotabId}).");
            }
        }

        /// <summary>
        /// Trips with the same Version keep their order, and a Trip without a Version goes last.
        /// </summary>
        [Fact]
        public void OrderByFeedVersion_EqualAndMissingVersions_StableWithMissingLast()
        {
            var noVersion = new Trip { Id = Id.Create(1L), Version = null };
            var firstOfTwo = new Trip { Id = Id.Create(2L), Version = 5 };
            var secondOfTwo = new Trip { Id = Id.Create(3L), Version = 5 };
            var earliest = new Trip { Id = Id.Create(4L), Version = 1 };

            var ordered = TripProcessor2.OrderByFeedVersion(new[] { noVersion, firstOfTwo, secondOfTwo, earliest });

            Assert.Equal(new[] { earliest.Id, firstOfTwo.Id, secondOfTwo.Id, noVersion.Id }, ordered.Select(trip => trip.Id));
        }
    }
}
