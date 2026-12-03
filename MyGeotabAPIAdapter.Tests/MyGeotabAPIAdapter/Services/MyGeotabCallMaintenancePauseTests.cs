using Geotab.Checkmate.ObjectModel;
using Microsoft.Extensions.Hosting;
using Moq;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.Caches;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.EntityMappers;
using MyGeotabAPIAdapter.Database.EntityPersisters;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.GeotabObjectMappers;
using MyGeotabAPIAdapter.Helpers;
using MyGeotabAPIAdapter.Logging;
using MyGeotabAPIAdapter.MyGeotabAPI;
using MyGeotabAPIAdapter.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// A service in the middle of a MyGeotab call that keeps timing out, or that MyGeotab keeps answering with "service
    /// temporarily unavailable", stays inside the MyGeotab API helper's retries: it never reaches any of the awaiter's
    /// waits, so it never counts as paused for database maintenance, and the maintenance service waits for it until its
    /// time limit (Level 2 is then skipped, and the periodic partition run fails). The service writes nothing to the
    /// adapter database during the call, so it can count as paused while the call goes on, as long as it then stays paused
    /// until maintenance ends. The tests run a feed service (<see cref="LogRecordProcessor2"/>, through the real
    /// <see cref="GenericGeotabObjectFeeder{T}"/>) and a cache service (<see cref="ZoneProcessor2"/>, through the real
    /// <see cref="GenericGeotabObjectCacher{T}"/>), each with the real <see cref="BackgroundServiceAwaiter{T}"/> and the real
    /// <see cref="StateMachine2{T}"/>, which the maintenance service asks which services it is still waiting for. The calls
    /// go through the real <see cref="MyGeotabAPIHelper"/> and MyGeotab API client to a <see cref="FakeMyGeotabServer"/>.
    /// Neither service is used with a real awaiter by any other test class, whose log tests could otherwise count the
    /// lines these write. The other tests check what goes with it: once MyGeotab answers, the service writes nothing until
    /// maintenance ends; a feed service waiting in its device filter counts as paused too; and a cache service's read of its
    /// database cache is finished before its call to MyGeotab starts, so no read is running while it counts as paused.
    /// </summary>
    public class MyGeotabCallMaintenancePauseTests
    {
        static readonly TimeSpan InRetriesTimeout = TimeSpan.FromSeconds(20);
        static readonly TimeSpan MarkTimeout = TimeSpan.FromSeconds(10);
        // The staggered schedule waits up to 10 seconds between the attempts these tests reach, and an attempt that hangs
        // ends at the client's 2-second timeout.
        static readonly TimeSpan EndTimeout = TimeSpan.FromSeconds(40);
        const int ClientTimeoutMilliseconds = 2000;
        const string FeedMethod = "GetFeed";
        const string EmptyFeedResult = "{\"data\":[],\"toVersion\":\"0000000000000042\"}";

        public static TheoryData<string, string> ServicesAndFailures => new()
        {
            { nameof(LogRecordProcessor2), "timeout" },
            { nameof(LogRecordProcessor2), "unavailable" },
            { nameof(ZoneProcessor2), "timeout" },
            { nameof(ZoneProcessor2), "unavailable" },
        };

        /// <summary>
        /// Repro: maintenance starts while the service is inside the retries of a MyGeotab call; the service must count as
        /// paused, so that the maintenance service no longer waits for it.
        /// </summary>
        [Theory(Timeout = 120000)]
        [MemberData(nameof(ServicesAndFailures))]
        public async Task WhileRetryingAMyGeotabCall_MaintenanceStarts_TheServiceCountsAsPaused(string serviceName, string failure)
        {
            var testToken = TestContext.Current.CancellationToken;
            var server = new FakeMyGeotabServer().Reply(FeedMethod, FailureReply(failure));
            using var harness = new Harness(serviceName, server);

            var run = harness.StartAsync(testToken);
            try
            {
                // The service is inside the call's retries: MyGeotab has failed it at least twice.
                Assert.True(await BecomesTrueWithinAsync(() => server.RequestCountFor(FeedMethod) >= 2, InRetriesTimeout, testToken),
                    $"{serviceName} did not reach the retries of its MyGeotab call within {InRetriesTimeout.TotalSeconds} seconds ({server.RequestCountFor(FeedMethod)} request(s)).");
                Assert.False(harness.IsMarkedPaused(), "The service was marked paused before maintenance started.");

                harness.StateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
                var paused = await BecomesTrueWithinAsync(() => harness.IsMarkedPaused() && !harness.IsWaitedFor(), MarkTimeout, testToken);

                Assert.True(paused, $"Maintenance was still waiting for {serviceName} {MarkTimeout.TotalSeconds} seconds after it started, while the service retried its MyGeotab call ({server.RequestCountFor(FeedMethod)} request(s)).");
            }
            finally
            {
                await harness.StopAsync(run, server, testToken);
            }
        }

        public static TheoryData<string> Services => new() { nameof(LogRecordProcessor2), nameof(ZoneProcessor2) };

        /// <summary>
        /// MyGeotab answers the service's call during maintenance, after the service counted as paused: the service stays
        /// paused, writing nothing to the adapter database, until maintenance ends, and then writes.
        /// </summary>
        [Theory(Timeout = 120000)]
        [MemberData(nameof(Services))]
        public async Task MyGeotabAnswersDuringMaintenance_TheServiceWritesNothingUntilMaintenanceEnds(string serviceName)
        {
            var testToken = TestContext.Current.CancellationToken;
            var server = new FakeMyGeotabServer().Reply(FeedMethod, FailureReply("unavailable"));
            using var harness = new Harness(serviceName, server);

            var run = harness.StartAsync(testToken);
            try
            {
                Assert.True(await BecomesTrueWithinAsync(() => server.RequestCountFor(FeedMethod) >= 2, InRetriesTimeout, testToken), $"{serviceName} did not reach the retries of its MyGeotab call.");
                harness.StateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
                Assert.True(await BecomesTrueWithinAsync(() => harness.IsMarkedPaused() && !harness.IsWaitedFor(), MarkTimeout, testToken), $"{serviceName} did not count as paused during its MyGeotab call.");

                var requestsBeforeTheAnswer = server.RequestCountFor(FeedMethod);
                server.Reply(FeedMethod, FakeMyGeotabServer.Result(EmptyFeedResult));
                Assert.True(await BecomesTrueWithinAsync(() => server.RequestCountFor(FeedMethod) > requestsBeforeTheAnswer, InRetriesTimeout, testToken), $"{serviceName} did not call MyGeotab again.");
                await Task.Delay(TimeSpan.FromSeconds(2), testToken);

                Assert.Equal(0, harness.UnitsOfWorkCreated);
                Assert.True(harness.IsMarkedPaused() && !harness.IsWaitedFor(), $"{serviceName} stopped counting as paused once MyGeotab answered, during maintenance.");

                harness.StateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);

                Assert.True(await BecomesTrueWithinAsync(() => harness.UnitsOfWorkCreated > 0, WriteTimeout, testToken), $"{serviceName} did not write within {WriteTimeout.TotalSeconds} seconds of maintenance ending.");
                Assert.DoesNotContain(harness.ServiceStateMachine.HandledExceptions, handled => handled.LogLevel == NLogLogLevelName.Fatal);
            }
            finally
            {
                harness.StateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                await harness.StopAsync(run, server, testToken);
            }
        }

        /// <summary>
        /// A feed service waiting in its device filter (as the real filter waits for the shared device cache's call to
        /// MyGeotab) when maintenance starts counts as paused; once the filter returns, it writes nothing until maintenance
        /// ends.
        /// </summary>
        [Fact(Timeout = 120000)]
        public async Task AFeedServiceWaitingInItsDeviceFilter_CountsAsPaused_AndWritesNothingUntilMaintenanceEnds()
        {
            var testToken = TestContext.Current.CancellationToken;
            var server = new FakeMyGeotabServer().Reply(FeedMethod, FakeMyGeotabServer.Result(OneLogRecordFeedResult));
            var filterer = new HeldDeviceFilterer();
            using var harness = new Harness(nameof(LogRecordProcessor2), server, deviceFilterer: filterer);

            var run = harness.StartAsync(testToken);
            try
            {
                await filterer.Entered.Task.WaitAsync(InRetriesTimeout, testToken);
                harness.StateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
                Assert.True(await BecomesTrueWithinAsync(() => harness.IsMarkedPaused() && !harness.IsWaitedFor(), MarkTimeout, testToken),
                    $"Maintenance was still waiting for the service {MarkTimeout.TotalSeconds} seconds after it started, while the service waited in its device filter.");

                filterer.Release.SetResult();
                await Task.Delay(TimeSpan.FromSeconds(2), testToken);
                Assert.Equal(0, harness.UnitsOfWorkCreated);

                harness.StateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);

                Assert.True(await BecomesTrueWithinAsync(() => harness.UnitsOfWorkCreated > 0, WriteTimeout, testToken), $"The service did not write within {WriteTimeout.TotalSeconds} seconds of maintenance ending.");
                Assert.DoesNotContain(harness.ServiceStateMachine.HandledExceptions, handled => handled.LogLevel == NLogLogLevelName.Fatal);
            }
            finally
            {
                harness.StateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                filterer.Release.TrySetResult();
                await harness.StopAsync(run, server, testToken);
            }
        }

        /// <summary>
        /// A cache service's first read of its database cache is finished before its call to MyGeotab starts, so the service
        /// never counts as paused while a read from the adapter database is running; it counts as paused during the call.
        /// Before, the read and the call ran at the same time.
        /// </summary>
        [Fact(Timeout = 120000)]
        public async Task ACacheServicesDatabaseCacheRead_IsFinishedBeforeItsMyGeotabCallStarts()
        {
            var testToken = TestContext.Current.CancellationToken;
            var server = new FakeMyGeotabServer().Reply(FeedMethod, FailureReply("unavailable"));
            var readRunning = 0;
            var readDone = false;
            // Recorded by the read itself, just before it ends, so that no preemption of the test between two checks can
            // mistake a call or a mark that came after the read for one during it. Neither undoes itself while maintenance
            // goes on, so a call or a mark at any time during the read is still seen at its end.
            var requestsAtTheReadsEnd = -1;
            var markedAtTheReadsEnd = false;
            Harness harnessForTheRead = null;
            var dbZoneCache = new Mock<IGenericGenericDbObjectCache<DbZone2, AdapterGenericDbObjectCache<DbZone2>>>();
            dbZoneCache.SetupGet(cache => cache.IsInitialized).Returns(() => Volatile.Read(ref readDone));
            dbZoneCache.Setup(cache => cache.InitializeAsync(It.IsAny<Databases>())).Returns(async () =>
            {
                Volatile.Write(ref readRunning, 1);
                await Task.Delay(TimeSpan.FromSeconds(2.5), testToken);
                Volatile.Write(ref requestsAtTheReadsEnd, server.RequestCountFor(FeedMethod));
                Volatile.Write(ref markedAtTheReadsEnd, Volatile.Read(ref harnessForTheRead).IsMarkedPaused());
                Volatile.Write(ref readRunning, 0);
                Volatile.Write(ref readDone, true);
            });
            using var harness = new Harness(nameof(ZoneProcessor2), server, dbZoneCache: dbZoneCache.Object);
            Volatile.Write(ref harnessForTheRead, harness);

            var run = harness.StartAsync(testToken);
            try
            {
                Assert.True(await BecomesTrueWithinAsync(() => Volatile.Read(ref readRunning) == 1, MarkTimeout, testToken), "The service never read its database cache.");
                // Maintenance starts during the read: the service's loop has already passed its maintenance wait.
                harness.StateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);

                Assert.True(await BecomesTrueWithinAsync(() => Volatile.Read(ref readDone) && harness.IsMarkedPaused(), InRetriesTimeout, testToken),
                    "The service did not finish its database cache read and then count as paused.");

                var requests = Volatile.Read(ref requestsAtTheReadsEnd);
                Assert.True(requests == 0, $"The service called MyGeotab while its database cache read was running ({requests} request(s) when the read ended).");
                Assert.False(Volatile.Read(ref markedAtTheReadsEnd), "The service counted as paused while its database cache read was running.");
                Assert.True(harness.IsMarkedPaused() && !harness.IsWaitedFor(), "The service did not count as paused during its MyGeotab call, after the read.");
            }
            finally
            {
                harness.StateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                await harness.StopAsync(run, server, testToken);
            }
        }

        // One LogRecord, at the version after the one the service last processed.
        const string OneLogRecordFeedResult = "{\"data\":[{\"latitude\":43.5,\"longitude\":-79.7,\"speed\":10,\"dateTime\":\"2026-01-01T00:00:00.000Z\",\"device\":{\"id\":\"b1\"},\"id\":\"b2A\"}],\"toVersion\":\"0000000000000042\"}";

        // Longer than the hold's 5-second check interval, with a margin for a busy machine.
        static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(15);

        /// <summary>
        /// A device filter that, at its first call, signals <see cref="Entered"/> and waits for <see cref="Release"/>; it then
        /// keeps no record, so that the service writes only its tracking.
        /// </summary>
        sealed class HeldDeviceFilterer : IGeotabDeviceFilterer
        {
            public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public string Id => nameof(HeldDeviceFilterer);

            public async Task<List<T>> ApplyDeviceFilterAsync<T>(CancellationTokenSource cancellationTokenSource, List<T> entitiesToBeFiltered) where T : Entity
            {
                Entered.TrySetResult();
#pragma warning disable VSTHRD003 // Avoid awaiting foreign Tasks: the test completes it.
                await Release.Task;
#pragma warning restore VSTHRD003
                return new List<T>();
            }
        }

        static string FailureReply(string failure) => failure switch
        {
            "timeout" => FakeMyGeotabServer.Hang,
            "unavailable" => FakeMyGeotabServer.Error("ServiceUnavailableException", "Service temporarily unavailable"),
            _ => throw new ArgumentOutOfRangeException(nameof(failure), failure, "Not a failure these tests cover."),
        };

        static async Task<bool> BecomesTrueWithinAsync(Func<bool> condition, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                if (condition())
                {
                    return true;
                }
                await Task.Delay(50, cancellationToken);
            }
            return condition();
        }

        /// <summary>
        /// One service, its real awaiter and the real state machine, with the service on the state machine's list and
        /// registered as taking part in maintenance pauses, past initialisation. The state machine is handed to the service
        /// through an <see cref="ExceptionRecordingStateMachine"/>, because the real one ends the process at a fatal
        /// exception.
        /// </summary>
        sealed class Harness : IDisposable
        {
            readonly CancellationTokenSource stopping = new();
            readonly BackgroundService service;
            readonly string serviceName;
            int unitsOfWorkCreated;

            /// <summary>
            /// Creates the harness.
            /// </summary>
            /// <param name="serviceName">The service to run.</param>
            /// <param name="server">The MyGeotab server the service calls.</param>
            /// <param name="deviceFilterer">The feed service's device filter; by default, one that keeps every record.</param>
            /// <param name="dbZoneCache">The cache service's database cache; by default, one whose reads complete at once.</param>
            public Harness(string serviceName, FakeMyGeotabServer server, IGeotabDeviceFilterer deviceFilterer = null, IGenericGenericDbObjectCache<DbZone2, AdapterGenericDbObjectCache<DbZone2>> dbZoneCache = null)
            {
                this.serviceName = serviceName;
                var options = new List<ServiceOptions> { new() { ServiceName = serviceName, PauseForDatabaseMaintenance = true } };
                StateMachine = new StateMachine2<DbMyGeotabVersionInfo2>(Mock.Of<IAdapterConfiguration>(), Mock.Of<IMyGeotabAPIHelper>(), options);
                StateMachine.SetStateReason(StateReason.ApplicationNotInitialized, false);
                StateMachine.RegisterService(serviceName, true);
                ServiceStateMachine = new ExceptionRecordingStateMachine(StateMachine);

                var helper = server.CreateHelper(ClientTimeoutMilliseconds);
                var configuration = new Mock<IAdapterConfiguration>();
                configuration.SetupGet(adapterConfiguration => adapterConfiguration.TimeoutSecondsForMyGeotabTasks).Returns(MyGeotabAPIHelper.MinTimeoutSeconds);
                configuration.SetupGet(adapterConfiguration => adapterConfiguration.EnableZoneCache).Returns(true);
                configuration.SetupGet(adapterConfiguration => adapterConfiguration.ZoneCacheUpdateIntervalMinutes).Returns(1);
                configuration.SetupGet(adapterConfiguration => adapterConfiguration.ZoneCacheRefreshIntervalMinutes).Returns(60);
                var tracker = new Mock<IServiceTracker<DbOServiceTracking2>>();
                tracker.Setup(serviceTracker => serviceTracker.GetLogRecordService2InfoAsync()).ReturnsAsync(new DbOServiceTracking2 { LastProcessedFeedVersion = 41 });
                tracker.Setup(serviceTracker => serviceTracker.GetDbOServiceTrackingListAsync()).ReturnsAsync(new List<DbOServiceTracking2>());
                var calls = new List<string>();
                var context = new Mock<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>();
                context
                    .Setup(unitOfWorkContext => unitOfWorkContext.CreateUnitOfWork(Databases.AdapterDatabase))
                    .Returns(() =>
                    {
                        Interlocked.Increment(ref unitsOfWorkCreated);
                        return new UnitOfWork(new FakeDbConnection("base", calls), 30);
                    });
                var prerequisiteChecker = Mock.Of<IPrerequisiteServiceChecker<DbOServiceTracking2>>();

                switch (serviceName)
                {
                    case nameof(LogRecordProcessor2):
                        service = new LogRecordProcessor2(configuration.Object, Mock.Of<IAdapterEnvironment<DbOServiceTracking2>>(),
                            new BackgroundServiceAwaiter<LogRecordProcessor2>(prerequisiteChecker, StateMachine),
                            Mock.Of<IDbLogRecord2DbEntityMetadata2EntityMapper>(mapper => mapper.CreateEntities(It.IsAny<List<DbLogRecord2>>()) == new List<DbEntityMetadata2>()),
                            Mock.Of<IExceptionHelper>(), Mock.Of<IGenericEntityPersister<DbEntityMetadata2>>(),
                            Mock.Of<IGenericEntityPersister<DbLogRecord2>>(), deviceFilterer ?? new FixedDeviceFilterer(true),
                            new GenericGeotabObjectFeeder<LogRecord>(configuration.Object, new DateTimeHelper(), helper, Mock.Of<IAdapterStopTokens>()),
                            Mock.Of<IGeotabLogRecordDbLogRecord2ObjectMapper>(mapper => mapper.CreateEntities(It.IsAny<List<LogRecord>>()) == new List<DbLogRecord2>()),
                            new KeepAllSampler<LogRecord>(), helper, tracker.Object,
                            ServiceStateMachine, context.Object, Mock.Of<IStoredFeedRecordIdReader>(), Mock.Of<IGcapBatchManifestRecorder>(), Mock.Of<IGcapWriterStatusReporter>(),
                            AdapterStopTokens);
                        break;
                    case nameof(ZoneProcessor2):
                        service = new ZoneProcessor2(configuration.Object, Mock.Of<IAdapterEnvironment<DbOServiceTracking2>>(),
                            new BackgroundServiceAwaiter<ZoneProcessor2>(prerequisiteChecker, StateMachine), Mock.Of<IExceptionHelper>(),
                            dbZoneCache ?? Mock.Of<IGenericGenericDbObjectCache<DbZone2, AdapterGenericDbObjectCache<DbZone2>>>(), Mock.Of<IGenericEntityPersister<DbStgZone2>>(),
                            Mock.Of<IGeotabZoneDbStgZone2ObjectMapper>(), helper, tracker.Object, ServiceStateMachine,
                            new GenericGeotabObjectCacher<Zone>(configuration.Object, new DateTimeHelper(), helper, Mock.Of<IAdapterStopTokens>()), context.Object,
                            Mock.Of<IGcapBatchManifestRecorder>(), Mock.Of<IGcapWriterStatusReporter>(), AdapterStopTokens);
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(serviceName), serviceName, "Not a service these tests cover.");
                }
            }

            public SwappableAdapterStopTokens AdapterStopTokens { get; } = new();

            public StateMachine2<DbMyGeotabVersionInfo2> StateMachine { get; }

            /// <summary>
            /// The state machine the service hands its exceptions to.
            /// </summary>
            public ExceptionRecordingStateMachine ServiceStateMachine { get; }

            /// <summary>
            /// The number of units of work the service has opened on the adapter database: its writes, here.
            /// </summary>
            public int UnitsOfWorkCreated => Volatile.Read(ref unitsOfWorkCreated);

            public bool IsMarkedPaused() => StateMachine.GetServicePauseStatuses().TryGetValue(serviceName, out var paused) && paused;

            public bool IsWaitedFor() => StateMachine.GetServicesNotYetPausedForDbMaintenance().Split(", ", StringSplitOptions.RemoveEmptyEntries).Contains(serviceName);

            /// <summary>
            /// Starts the service's loop (its ExecuteAsync) and returns its task.
            /// </summary>
            public Task StartAsync(CancellationToken testCancellationToken)
            {
                testCancellationToken.Register(stopping.Cancel);
                var executeAsync = typeof(BackgroundService).GetMethod("ExecuteAsync", BindingFlags.Instance | BindingFlags.NonPublic);
                return (Task)executeAsync.Invoke(service, new object[] { stopping.Token });
            }

            /// <summary>
            /// Stops the service and lets MyGeotab answer, since the MyGeotab API helper's retries of these calls take no
            /// stop token, and waits for the service's loop to end. How it ends is not under test.
            /// </summary>
            public async Task StopAsync(Task run, FakeMyGeotabServer server, CancellationToken testCancellationToken)
            {
                await stopping.CancelAsync();
                server.Reply(FeedMethod, FakeMyGeotabServer.Result(EmptyFeedResult));
#pragma warning disable VSTHRD003 // Avoid awaiting foreign Tasks: the loop is the test's own, started by it.
                try
                {
                    await run.WaitAsync(EndTimeout, testCancellationToken);
                }
                catch (TimeoutException)
                {
                    // Reported, not thrown, so that it doesn't hide the test's own result.
                    TestContext.Current.TestOutputHelper?.WriteLine($"The service's loop had not ended {EndTimeout.TotalSeconds} seconds after the stop.");
                }
                catch (Exception)
                {
                }
#pragma warning restore VSTHRD003
            }

            public void Dispose() => stopping.Dispose();
        }
    }
}
