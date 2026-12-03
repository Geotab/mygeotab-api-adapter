using Dapper;
using GeotabDIGAdapter;
using GeotabDIGAdapter.Services;
using Microsoft.Extensions.Hosting;
using Moq;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.EntityMappers;
using MyGeotabAPIAdapter.Database.EntityPersisters;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.DeviceLookup;
using MyGeotabAPIAdapter.DIGAPI;
using MyGeotabAPIAdapter.Exceptions;
using MyGeotabAPIAdapter.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Tests.UnitOfWorkPartialCommitDatabaseTests;
using DIGAdapterEnvironment = GeotabDIGAdapter.IAdapterEnvironment<MyGeotabAPIAdapter.Database.Models.DbGdaOServiceTracking>;
using DIGIStateMachine = GeotabDIGAdapter.IStateMachine<MyGeotabAPIAdapter.Database.Models.DbGdaMiddlewareVersionInfo>;
using DIGPrerequisiteServiceChecker = GeotabDIGAdapter.IPrerequisiteServiceChecker<MyGeotabAPIAdapter.Database.Models.DbGdaOServiceTracking>;
using DIGServiceTracker = GeotabDIGAdapter.IServiceTracker<MyGeotabAPIAdapter.Database.Models.DbGdaOServiceTracking>;
using DIGState = GeotabDIGAdapter.State;
using DIGStateReason = GeotabDIGAdapter.StateReason;
using DIGStateMachine = GeotabDIGAdapter.StateMachine<MyGeotabAPIAdapter.Database.Models.DbGdaMiddlewareVersionInfo>;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// A Geotab DIG Adapter service in the middle of a DIG API call that the DIG API keeps failing stays inside the DIG API
    /// helper's retries, which go on for as long as the failure does. Unless the service counts as paused for database
    /// maintenance while it is there, the maintenance service waits for it until its time limit and then abandons its run.
    /// The tests run the two services that call the DIG API while they take part in the pause, <see cref="TelemetryDataService"/>
    /// (posting records it has claimed from a queue) and <see cref="InvalidRecordRetrievalService"/> (retrieving invalid
    /// records), each with the real <see cref="GeotabDIGAdapter.BackgroundServiceAwaiter{T}"/> and the real
    /// <see cref="GeotabDIGAdapter.StateMachine{T}"/>, which the maintenance service asks which services it is still waiting for. The
    /// state machine is wrapped so that the exceptions the service hands it are recorded rather than acted on: the real one
    /// ends the process on a Fatal one. The calls go through the real <see cref="DIGAPIHelper"/> to a local stand-in for the
    /// DIG API (<see cref="DigStandIn"/>), given to the helper as its HTTP client's handler.
    /// <para>
    /// Further tests cover what follows: a service that counted as paused is held after DIG answers until maintenance ends,
    /// and records the answer only then (or, at a stop, within the grace period); an exception is passed on at once; a
    /// healthy call is not held; and between the calls of one iteration the service pauses for maintenance.
    /// </para>
    /// <para>
    /// Two more tests use the same harness for the invalid record retrieval's 64-bit values: DIG declares its result keys
    /// and counts as 64-bit integers, so the service must store a key beyond the 32-bit range through its entity persister and
    /// send it back, and must not stop for a count beyond that range.
    /// </para>
    /// <para>
    /// Opt-in, because each test needs a database it may change: set GEOTABDIGADAPTER_TEST_POSTGRESQL_CONNECTIONSTRING
    /// and/or GEOTABDIGADAPTER_TEST_SQLSERVER_CONNECTIONSTRING to the connection string of a scratch database holding the
    /// current gda schema. Without a connection string, a test is skipped. A test refuses to run if the table its service
    /// reads holds any row the service would take too. The telemetry tests add queue rows with a ThirdPartyId of their own,
    /// and delete every row carrying it afterwards, from the queue and its fail table; the invalid record tests delete the
    /// invalid records they caused, which carry a serial number of their own, and put the invalid records cursor back as
    /// they found it.
    /// </para>
    /// </summary>
    [Collection(nameof(DIGOrchestratorStopTestCollection))]
    public class DIGAPICallMaintenancePauseDatabaseTests
    {
        // An HTTP 503 whose body says the service is unavailable is retried every second.
        static readonly TimeSpan InRetriesTimeout = TimeSpan.FromSeconds(30);
        static readonly TimeSpan PausedTimeout = TimeSpan.FromSeconds(10);
        static readonly TimeSpan EndTimeout = TimeSpan.FromSeconds(40);

        public static TheoryData<string, string> ServicesAndProviders => new()
        {
            { nameof(TelemetryDataService), "PostgreSQL" },
            { nameof(TelemetryDataService), "SQLServer" },
            { nameof(InvalidRecordRetrievalService), "PostgreSQL" },
            { nameof(InvalidRecordRetrievalService), "SQLServer" },
        };

        public static TheoryData<string> Providers => new() { "PostgreSQL", "SQLServer" };

        /// <summary>
        /// Repro: maintenance starts while the service is inside the retries of a DIG API call; the service must count as
        /// paused, so that the maintenance service no longer waits for it.
        /// </summary>
        [Theory(Timeout = 120000)]
        [MemberData(nameof(ServicesAndProviders))]
        public async Task WhileRetryingADIGCall_MaintenanceStarts_TheServiceCountsAsPaused(string serviceName, string provider)
        {
            var testToken = TestContext.Current.CancellationToken;
            var connectionString = DigConnectionStringOrSkip(provider);
            using var standIn = new DigStandIn { Data = DigStandIn.Behaviour.ServiceUnavailable };
            await using var harness = await Harness.CreateAsync(serviceName, provider, connectionString, standIn, testToken);

            harness.Start();
            try
            {
                Assert.True(await BecomesTrueWithinAsync(() => standIn.DataCount >= 2, InRetriesTimeout, testToken),
                    $"{serviceName} did not reach the retries of its DIG API call within {InRetriesTimeout.TotalSeconds} seconds ({standIn.DataCount} request(s)).");
                Assert.False(harness.IsMarkedPaused(), "The service was marked paused before maintenance started.");

                harness.SetMaintenance(true);
                var paused = await BecomesTrueWithinAsync(harness.IsCountedAsPaused, PausedTimeout, testToken);

                Assert.True(paused, $"Maintenance was still waiting for {serviceName} {PausedTimeout.TotalSeconds} seconds after it started, while the service retried its DIG API call ({standIn.DataCount} request(s)).");
            }
            finally
            {
                harness.SetMaintenance(false);
                await harness.StopAsync(testToken);
            }
        }

        /// <summary>
        /// A post that DIG accepts while the service counts as paused: the service is held, its records stay in the queue
        /// (claimed, not deleted, nothing moved to the fail table) until maintenance ends, and are deleted then. It says at
        /// once, at Info, that DIG accepted them during maintenance.
        /// </summary>
        [Theory(Timeout = 120000)]
        [MemberData(nameof(Providers))]
        public async Task APostAcceptedWhileCountedAsPaused_IsHeld_AndItsRecordsAreDeletedOnlyOnceMaintenanceEnds(string provider)
        {
            var testToken = TestContext.Current.CancellationToken;
            var connectionString = DigConnectionStringOrSkip(provider);
            using var capture = new LogLineCapture(typeof(TelemetryDataService));
            using var standIn = new DigStandIn { Data = DigStandIn.Behaviour.SucceedWhenReleased };
            await using var harness = await Harness.CreateAsync(nameof(TelemetryDataService), provider, connectionString, standIn, testToken);

            harness.Start();
            try
            {
                await ReachCountedAsPausedInACallAsync(harness, standIn, testToken);

                standIn.ReleaseGate.TrySetResult();
                Assert.True(await BecomesTrueWithinAsync(() => capture.Lines.Any(IsAcceptedDuringMaintenanceLine), HeldTimeout, testToken),
                    "The service did not say that DIG accepted its records during maintenance.");
                await Task.Delay(HoldObservation, testToken);

                Assert.True(harness.IsCountedAsPaused(), "The service stopped counting as paused during maintenance, once DIG answered.");
                Assert.Equal(1, await harness.CountClaimedQueueRowsAsync());
                Assert.Equal(0, await harness.CountFailRowsAsync());

                harness.SetMaintenance(false);
                Assert.True(await BecomesTrueWithinAsync(async () => await harness.CountQueueRowsAsync() == 0, ResumeTimeout, testToken),
                    $"The accepted records were not deleted from the queue within {ResumeTimeout.TotalSeconds} seconds of maintenance ending.");
                Assert.Equal(0, await harness.CountFailRowsAsync());
                Assert.Equal(1, standIn.DataCount);
            }
            finally
            {
                harness.SetMaintenance(false);
                await harness.StopAsync(testToken);
            }
        }

        /// <summary>
        /// A post whose failure result comes back while the service counts as paused: the service is held, and its records move
        /// to the fail table only once maintenance ends.
        /// </summary>
        [Theory(Timeout = 120000)]
        [MemberData(nameof(Providers))]
        public async Task APostRejectedWhileCountedAsPaused_IsHeld_AndItsRecordsAreFailedOnlyOnceMaintenanceEnds(string provider)
        {
            var testToken = TestContext.Current.CancellationToken;
            var connectionString = DigConnectionStringOrSkip(provider);
            using var standIn = new DigStandIn { Data = DigStandIn.Behaviour.FailWhenReleased };
            await using var harness = await Harness.CreateAsync(nameof(TelemetryDataService), provider, connectionString, standIn, testToken);

            harness.Start();
            try
            {
                await ReachCountedAsPausedInACallAsync(harness, standIn, testToken);

                standIn.ReleaseGate.TrySetResult();
                await Task.Delay(HoldObservation, testToken);

                Assert.True(harness.IsCountedAsPaused(), "The service stopped counting as paused during maintenance, once DIG answered.");
                Assert.Equal(0, await harness.CountFailRowsAsync());
                Assert.Equal(1, await harness.CountClaimedQueueRowsAsync());

                harness.SetMaintenance(false);
                Assert.True(await BecomesTrueWithinAsync(async () => await harness.CountFailRowsAsync() == 1, ResumeTimeout, testToken),
                    $"The rejected records were not moved to the fail table within {ResumeTimeout.TotalSeconds} seconds of maintenance ending.");
                Assert.Equal(0, await harness.CountQueueRowsAsync());
            }
            finally
            {
                harness.SetMaintenance(false);
                await harness.StopAsync(testToken);
            }
        }

        /// <summary>
        /// A stop while the service is held after DIG answered, during maintenance: DIG's answer is still recorded, within the
        /// stop's grace period, so that records DIG accepted are not posted again, and records it rejected are failed.
        /// </summary>
        [Theory(Timeout = 120000)]
        [InlineData("PostgreSQL", true)]
        [InlineData("SQLServer", true)]
        [InlineData("PostgreSQL", false)]
        [InlineData("SQLServer", false)]
        public async Task AStopWhileHeldAfterDIGAnswered_StillRecordsTheAnswer(string provider, bool digAccepts)
        {
            var testToken = TestContext.Current.CancellationToken;
            var connectionString = DigConnectionStringOrSkip(provider);
            using var standIn = new DigStandIn { Data = digAccepts ? DigStandIn.Behaviour.SucceedWhenReleased : DigStandIn.Behaviour.FailWhenReleased };
            await using var harness = await Harness.CreateAsync(nameof(TelemetryDataService), provider, connectionString, standIn, testToken);

            harness.Start();
            try
            {
                await ReachCountedAsPausedInACallAsync(harness, standIn, testToken);

                standIn.ReleaseGate.TrySetResult();
                await Task.Delay(HoldObservation, testToken);
                Assert.Equal(1, await harness.CountClaimedQueueRowsAsync());
                Assert.True(harness.IsCountedAsPaused(), "The service was not held after DIG answered.");

                harness.SignalStop();
                await harness.WaitForEndAsync(testToken);

                Assert.Equal(0, await harness.CountQueueRowsAsync());
                Assert.Equal(digAccepts ? 0 : 1, await harness.CountFailRowsAsync());
            }
            finally
            {
                harness.SetMaintenance(false);
                await harness.StopAsync(testToken);
            }
        }

        /// <summary>
        /// A DIG API call that fails with an exception while the service counts as paused (a login that gave up, which no
        /// retry policy retries and which the helper passes on rather than turning into a failure result) is passed on at once,
        /// during maintenance: the service stops counting as paused for its call, writes nothing, and pauses at its loop's
        /// maintenance wait.
        /// </summary>
        [Theory(Timeout = 120000)]
        [MemberData(nameof(ServicesAndProviders))]
        public async Task ACallThatThrowsWhileCountedAsPaused_IsPassedOnAtOnce_AndWritesNothing(string serviceName, string provider)
        {
            var testToken = TestContext.Current.CancellationToken;
            var connectionString = DigConnectionStringOrSkip(provider);
            using var capture = new LogLineCapture(typeof(global::GeotabDIGAdapter.BackgroundServiceAwaiter<>));
            using var standIn = new DigStandIn { Data = DigStandIn.Behaviour.ServiceUnavailable };
            await using var harness = await Harness.CreateAsync(serviceName, provider, connectionString, standIn, testToken);

            harness.Start();
            try
            {
                Assert.True(await BecomesTrueWithinAsync(() => standIn.DataCount >= 2, InRetriesTimeout, testToken),
                    $"{serviceName} did not reach the retries of its DIG API call within {InRetriesTimeout.TotalSeconds} seconds.");
                harness.SetMaintenance(true);
                Assert.True(await BecomesTrueWithinAsync(harness.IsCountedAsPaused, PausedTimeout, testToken),
                    $"{serviceName} did not count as paused during its DIG API call's retries.");

                standIn.RejectAuthentication = true;
                await harness.LogInAndGiveUpAsync(testToken);

                // The next attempt, a second later, fails at once.
                Assert.True(await BecomesTrueWithinAsync(() => harness.RecordingStateMachine.HandledExceptions.Any(exception => exception is DIGLoginFailedException), FailureTimeout, testToken),
                    $"{serviceName}'s failed DIG API call was not passed on within {FailureTimeout.TotalSeconds} seconds, during maintenance.");
                Assert.Contains($"WARN|******** {serviceName} no longer counts as paused for database maintenance: its wait for the DIG API failed.", capture.Lines);
                Assert.True(await BecomesTrueWithinAsync(harness.IsCountedAsPaused, PausedTimeout, testToken),
                    $"{serviceName} did not pause at its loop's maintenance wait after its call failed.");

                if (serviceName == nameof(TelemetryDataService))
                {
                    Assert.Equal(1, await harness.CountQueueRowsAsync());
                    Assert.Equal(0, await harness.CountFailRowsAsync());
                }
                else
                {
                    AssertSameCursor(harness.CursorBefore, await harness.GetCursorAsync());
                    Assert.Equal(0, await harness.CountInvalidRecordsAsync());
                }
            }
            finally
            {
                harness.SetMaintenance(false);
                await harness.StopAsync(testToken);
            }
        }

        /// <summary>
        /// An invalid record retrieval that DIG answers while the service counts as paused: the service is held, and stores
        /// neither the invalid records nor the new cursor until maintenance ends.
        /// </summary>
        [Theory(Timeout = 120000)]
        [MemberData(nameof(Providers))]
        public async Task AnInvalidRecordRetrievalAnsweredWhileCountedAsPaused_IsHeld_AndStoresNothingUntilMaintenanceEnds(string provider)
        {
            var testToken = TestContext.Current.CancellationToken;
            var connectionString = DigConnectionStringOrSkip(provider);
            using var standIn = new DigStandIn { Data = DigStandIn.Behaviour.SucceedWhenReleased, InvalidRecordPagesLeft = 1 };
            await using var harness = await Harness.CreateAsync(nameof(InvalidRecordRetrievalService), provider, connectionString, standIn, testToken);

            harness.Start();
            try
            {
                await ReachCountedAsPausedInACallAsync(harness, standIn, testToken);

                standIn.ReleaseGate.TrySetResult();
                await Task.Delay(HoldObservation, testToken);

                Assert.True(harness.IsCountedAsPaused(), "The service stopped counting as paused during maintenance, once DIG answered.");
                Assert.Equal(0, standIn.InvalidRecordPagesLeft);
                Assert.Equal(0, await harness.CountInvalidRecordsAsync());
                AssertSameCursor(harness.CursorBefore, await harness.GetCursorAsync());

                harness.SetMaintenance(false);
                Assert.True(await BecomesTrueWithinAsync(async () => await harness.CountInvalidRecordsAsync() == 1, ResumeTimeout, testToken),
                    $"The invalid record was not stored within {ResumeTimeout.TotalSeconds} seconds of maintenance ending.");
                Assert.True(await BecomesTrueWithinAsync(async () => (await harness.GetCursorAsync())?.NextResultKey > 1000, ResumeTimeout, testToken),
                    "The cursor was not moved on once maintenance ended.");
            }
            finally
            {
                harness.SetMaintenance(false);
                await harness.StopAsync(testToken);
            }
        }

        /// <summary>
        /// Maintenance starts during the first of several posts in one iteration. The posts are quick, and the call's own
        /// checks are put out of reach, so that only the check between posts can pause the service: it must pause there, with
        /// the second batch's records still claimed, and post them only once maintenance ends.
        /// </summary>
        [Theory(Timeout = 180000)]
        [MemberData(nameof(Providers))]
        public async Task MaintenanceBetweenPosts_TheServicePausesBeforeTheNextPost(string provider)
        {
            var testToken = TestContext.Current.CancellationToken;
            var connectionString = DigConnectionStringOrSkip(provider);
            using var standIn = new DigStandIn { Data = DigStandIn.Behaviour.Succeed };
            standIn.NextData.Enqueue(DigStandIn.Behaviour.SucceedWhenReleased);
            await using var harness = await Harness.CreateAsync(nameof(TelemetryDataService), provider, connectionString, standIn, testToken,
                recordCount: TwoBatches, maintenanceCheckInterval: OutOfReach, digCallFirstCheckDelay: OutOfReach);

            harness.Start();
            try
            {
                Assert.True(await BecomesTrueWithinAsync(() => standIn.DataCount >= 1, InRetriesTimeout, testToken),
                    $"The service did not make its first post within {InRetriesTimeout.TotalSeconds} seconds.");
                harness.SetMaintenance(true);
                standIn.ReleaseGate.TrySetResult();

                Assert.True(await BecomesTrueWithinAsync(harness.IsCountedAsPaused, PausedTimeout, testToken),
                    "The service did not pause between its posts.");
                Assert.Equal(1, standIn.DataCount);
                await Task.Delay(HoldObservation, testToken);
                Assert.Equal(1, standIn.DataCount);
                Assert.Equal(1, await harness.CountClaimedQueueRowsAsync());
                Assert.Equal(1, await harness.CountQueueRowsAsync());

                harness.SetMaintenance(false);
                Assert.True(await BecomesTrueWithinAsync(async () => standIn.DataCount >= 2 && await harness.CountQueueRowsAsync() == 0, ResumeTimeout, testToken),
                    $"The second post was not made, and its records deleted, within {ResumeTimeout.TotalSeconds} seconds of maintenance ending ({standIn.DataCount} post(s)).");
            }
            finally
            {
                harness.SetMaintenance(false);
                await harness.StopAsync(testToken);
            }
        }

        /// <summary>
        /// Maintenance starts during the first of several invalid record retrievals in one iteration. The calls are quick, and
        /// the call's own checks are put out of reach, so that only the check between pages can pause the service: it must
        /// pause there, and ask for the next page only once maintenance ends.
        /// </summary>
        [Theory(Timeout = 120000)]
        [MemberData(nameof(Providers))]
        public async Task MaintenanceBetweenPages_TheServicePausesBeforeTheNextPage(string provider)
        {
            var testToken = TestContext.Current.CancellationToken;
            var connectionString = DigConnectionStringOrSkip(provider);
            using var standIn = new DigStandIn { Data = DigStandIn.Behaviour.Succeed, InvalidRecordPagesLeft = 1 };
            standIn.NextData.Enqueue(DigStandIn.Behaviour.SucceedWhenReleased);
            await using var harness = await Harness.CreateAsync(nameof(InvalidRecordRetrievalService), provider, connectionString, standIn, testToken,
                maintenanceCheckInterval: OutOfReach, digCallFirstCheckDelay: OutOfReach);

            harness.Start();
            try
            {
                Assert.True(await BecomesTrueWithinAsync(() => standIn.DataCount >= 1, InRetriesTimeout, testToken),
                    $"The service did not ask for its first page within {InRetriesTimeout.TotalSeconds} seconds.");
                harness.SetMaintenance(true);
                standIn.ReleaseGate.TrySetResult();

                Assert.True(await BecomesTrueWithinAsync(harness.IsCountedAsPaused, PausedTimeout, testToken),
                    "The service did not pause between its pages.");
                Assert.Equal(1, standIn.DataCount);
                Assert.Equal(1, await harness.CountInvalidRecordsAsync());
                await Task.Delay(HoldObservation, testToken);
                Assert.Equal(1, standIn.DataCount);

                harness.SetMaintenance(false);
                Assert.True(await BecomesTrueWithinAsync(() => standIn.DataCount >= 2, ResumeTimeout, testToken),
                    $"The next page was not asked for within {ResumeTimeout.TotalSeconds} seconds of maintenance ending.");
            }
            finally
            {
                harness.SetMaintenance(false);
                await harness.StopAsync(testToken);
            }
        }

        /// <summary>
        /// A stop during the second post's retries, after the first post's records were accepted and deleted: the second
        /// batch's records stay in the queue, claimed, neither deleted nor failed, so that they are posted again. The first
        /// batch's answer must not be taken for the second's.
        /// </summary>
        [Theory(Timeout = 180000)]
        [MemberData(nameof(Providers))]
        public async Task AStopDuringALaterPostsRetries_LeavesThatBatchQueued(string provider)
        {
            var testToken = TestContext.Current.CancellationToken;
            var connectionString = DigConnectionStringOrSkip(provider);
            using var standIn = new DigStandIn { Data = DigStandIn.Behaviour.ServiceUnavailable };
            standIn.NextData.Enqueue(DigStandIn.Behaviour.Succeed);
            await using var harness = await Harness.CreateAsync(nameof(TelemetryDataService), provider, connectionString, standIn, testToken, recordCount: TwoBatches);

            harness.Start();
            try
            {
                Assert.True(await BecomesTrueWithinAsync(() => standIn.DataCount >= 3, InRetriesTimeout, testToken),
                    $"The service did not reach the retries of its second post within {InRetriesTimeout.TotalSeconds} seconds ({standIn.DataCount} request(s)).");
                Assert.True(await BecomesTrueWithinAsync(async () => await harness.CountQueueRowsAsync() == 1, ResumeTimeout, testToken),
                    "The first batch's accepted records were not deleted.");

                harness.SignalStop();
                await harness.WaitForEndAsync(testToken);

                Assert.Equal(1, await harness.CountQueueRowsAsync());
                Assert.Equal(1, await harness.CountClaimedQueueRowsAsync());
                Assert.Equal(0, await harness.CountFailRowsAsync());
            }
            finally
            {
                await harness.StopAsync(testToken);
            }
        }

        /// <summary>
        /// A healthy post, answered in about two seconds, while maintenance starts during it: the service is not counted as
        /// paused for the call and not held, so DIG's answer is recorded at once, and the service then pauses at its loop's
        /// maintenance wait.
        /// </summary>
        [Theory(Timeout = 120000)]
        [MemberData(nameof(Providers))]
        public async Task AHealthyPostDuringMaintenance_IsNotHeld_AndTheServicePausesAfterIt(string provider)
        {
            var testToken = TestContext.Current.CancellationToken;
            var connectionString = DigConnectionStringOrSkip(provider);
            using var capture = new LogLineCapture(typeof(TelemetryDataService));
            using var standIn = new DigStandIn { Data = DigStandIn.Behaviour.SucceedAfterDelay, SucceedDelay = TimeSpan.FromSeconds(2) };
            await using var harness = await Harness.CreateAsync(nameof(TelemetryDataService), provider, connectionString, standIn, testToken);

            harness.Start();
            try
            {
                Assert.True(await BecomesTrueWithinAsync(() => standIn.DataCount >= 1, InRetriesTimeout, testToken),
                    $"The service did not make its post within {InRetriesTimeout.TotalSeconds} seconds.");
                harness.SetMaintenance(true);

                Assert.True(await BecomesTrueWithinAsync(async () => await harness.CountQueueRowsAsync() == 0, PausedTimeout, testToken),
                    $"The accepted records were not deleted within {PausedTimeout.TotalSeconds} seconds, during maintenance: the healthy post was held.");
                Assert.True(await BecomesTrueWithinAsync(harness.IsCountedAsPaused, PausedTimeout, testToken),
                    "The service did not pause at its loop's maintenance wait after the post.");
                Assert.DoesNotContain(capture.Lines, IsAcceptedDuringMaintenanceLine);
                Assert.Equal(1, standIn.DataCount);
            }
            finally
            {
                harness.SetMaintenance(false);
                await harness.StopAsync(testToken);
            }
        }

        // The key before the first one the stand-in answers with, in the tests of 64-bit keys: 2^32, beyond int.MaxValue and uint.MaxValue.
        const long KeyStartBeyondInt32 = 4294967296L;

        /// <summary>
        /// DIG answers with result keys beyond the 32-bit range: the service stores each page's NextResultKey in the cursor
        /// through its entity persister, and the next request sends it back, on both engines. Before the keys were 64-bit the
        /// answer could not be read, and the service never moved past it.
        /// </summary>
        [Theory(Timeout = 120000)]
        [MemberData(nameof(Providers))]
        public async Task InvalidRecordKeysBeyondInt32_AreStoredInTheCursor_AndSentWithTheNextRequest(string provider)
        {
            var testToken = TestContext.Current.CancellationToken;
            var connectionString = DigConnectionStringOrSkip(provider);
            using var standIn = new DigStandIn { Data = DigStandIn.Behaviour.Succeed, InvalidRecordPagesLeft = 2, InvalidRecordKeyStart = KeyStartBeyondInt32 };
            await using var harness = await Harness.CreateAsync(nameof(InvalidRecordRetrievalService), provider, connectionString, standIn, testToken);

            // Each page's key is one above the one before, and its next key 1000 above its key.
            var firstNextKey = KeyStartBeyondInt32 + 1 + 1000;
            var secondNextKey = KeyStartBeyondInt32 + 2 + 1000;

            harness.Start();
            try
            {
                Assert.True(await BecomesTrueWithinAsync(async () => (await harness.GetCursorAsync())?.NextResultKey == secondNextKey, ResumeTimeout, testToken),
                    $"The cursor did not reach {secondNextKey} within {ResumeTimeout.TotalSeconds} seconds; it holds {(await harness.GetCursorAsync())?.NextResultKey}, after {standIn.DataCount} request(s). Exceptions handed to the state machine: {string.Join("; ", harness.RecordingStateMachine.HandledExceptions.Select(exception => exception.Message))}");
                Assert.True(await BecomesTrueWithinAsync(() => standIn.InvalidRecordRequestKeys.Count >= 3, ResumeTimeout, testToken),
                    "The service did not make its third request.");

                var requestedKeys = standIn.InvalidRecordRequestKeys.ToArray();
                var cursorBeforeKey = harness.CursorBefore?.NextResultKey ?? 0;
                Assert.Equal(cursorBeforeKey == 0 ? (long?)null : cursorBeforeKey, requestedKeys[0]);
                Assert.Equal(firstNextKey, requestedKeys[1]);
                Assert.Equal(secondNextKey, requestedKeys[2]);
                Assert.Equal(2, await harness.CountInvalidRecordsAsync());
                Assert.Empty(harness.RecordingStateMachine.HandledExceptions);
            }
            finally
            {
                await harness.StopAsync(testToken);
            }
        }

        /// <summary>
        /// DIG reports a page's CurrentNumberOfInvalidRecords as a 64-bit count, and an answer reporting one beyond the 32-bit
        /// range must not stop the service: the cursor advances, the page's records are stored, nothing is handed to the state
        /// machine, and the tracking record's batch size, a 32-bit metric, is limited to int.MaxValue.
        /// </summary>
        [Theory(Timeout = 120000)]
        [MemberData(nameof(Providers))]
        public async Task AnInvalidRecordCountBeyondInt32_LeavesTheServiceRunning_AndTheBatchSizeIsClamped(string provider)
        {
            var testToken = TestContext.Current.CancellationToken;
            var connectionString = DigConnectionStringOrSkip(provider);
            using var standIn = new DigStandIn
            {
                Data = DigStandIn.Behaviour.Succeed,
                InvalidRecordPagesLeft = 1,
                InvalidRecordKeyStart = KeyStartBeyondInt32,
                InvalidRecordReportedCount = (long)int.MaxValue + 1,
            };
            await using var harness = await Harness.CreateAsync(nameof(InvalidRecordRetrievalService), provider, connectionString, standIn, testToken);

            harness.Start();
            try
            {
                Assert.True(await BecomesTrueWithinAsync(() => harness.TrackedMetrics.Any(metrics => metrics.LastBatchSize == int.MaxValue), ResumeTimeout, testToken),
                    $"The service did not record a batch size of int.MaxValue within {ResumeTimeout.TotalSeconds} seconds; recorded: {string.Join(", ", harness.TrackedMetrics.Select(metrics => metrics.LastBatchSize))}. Exceptions handed to the state machine: {string.Join("; ", harness.RecordingStateMachine.HandledExceptions.Select(exception => exception.Message))}");
                Assert.Equal(KeyStartBeyondInt32 + 1 + 1000, (await harness.GetCursorAsync())?.NextResultKey);
                Assert.Equal(1, await harness.CountInvalidRecordsAsync());
                Assert.Empty(harness.RecordingStateMachine.HandledExceptions);

                // Still running: it makes its next iteration's request after the interval.
                var requestsSoFar = standIn.DataCount;
                Assert.True(await BecomesTrueWithinAsync(() => standIn.DataCount > requestsSoFar, ResumeTimeout, testToken),
                    "The service made no further request, so it is no longer running.");
            }
            finally
            {
                await harness.StopAsync(testToken);
            }
        }

        // How long a test watches a held service, to see that it stays held.
        static readonly TimeSpan HoldObservation = TimeSpan.FromSeconds(3);
        // How long, after DIG answers, the service takes to say so.
        static readonly TimeSpan HeldTimeout = TimeSpan.FromSeconds(10);
        // Longer than the hold's and the loop's 5-second maintenance checks, with a margin for a busy machine.
        static readonly TimeSpan ResumeTimeout = TimeSpan.FromSeconds(20);
        // A failing attempt is retried a second later, and then fails at once.
        static readonly TimeSpan FailureTimeout = TimeSpan.FromSeconds(5);
        // A check interval no test reaches.
        static readonly TimeSpan OutOfReach = TimeSpan.FromMinutes(30);
        // One more record than the DIG API takes in one post, so that an iteration makes two.
        const int TwoBatches = 5001;

        static bool IsAcceptedDuringMaintenanceLine(string line) =>
            line.StartsWith("INFO|DIG accepted 1 record(s) ", StringComparison.Ordinal) && line.Contains($"(TrackingId: {DigStandIn.TrackingId}) during database maintenance. They are deleted from their queues once maintenance ends.", StringComparison.Ordinal);

        /// <summary>
        /// Waits for the service's first DIG API call to reach the stand-in, starts maintenance, and waits for the service to
        /// count as paused while the call goes on.
        /// </summary>
        static async Task ReachCountedAsPausedInACallAsync(Harness harness, DigStandIn standIn, CancellationToken cancellationToken)
        {
            Assert.True(await BecomesTrueWithinAsync(() => standIn.DataCount >= 1, InRetriesTimeout, cancellationToken),
                $"{harness.ServiceName} did not make its DIG API call within {InRetriesTimeout.TotalSeconds} seconds.");
            Assert.False(harness.IsMarkedPaused(), "The service was marked paused before maintenance started.");
            harness.SetMaintenance(true);
            Assert.True(await BecomesTrueWithinAsync(harness.IsCountedAsPaused, PausedTimeout, cancellationToken),
                $"{harness.ServiceName} did not count as paused within {PausedTimeout.TotalSeconds} seconds of maintenance starting during its DIG API call.");
        }

        static void AssertSameCursor(CursorRow expected, CursorRow actual)
        {
            Assert.Equal(expected?.NextResultKey, actual?.NextResultKey);
            Assert.Equal(expected?.LastUpdatedUtc, actual?.LastUpdatedUtc);
        }

        static string DigConnectionStringOrSkip(string provider)
        {
            var variable = provider == "PostgreSQL" ? "GEOTABDIGADAPTER_TEST_POSTGRESQL_CONNECTIONSTRING" : "GEOTABDIGADAPTER_TEST_SQLSERVER_CONNECTIONSTRING";
            var connectionString = Environment.GetEnvironmentVariable(variable);
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                Assert.Skip($"Set {variable} to the connection string of a scratch database holding the gda schema to run this test.");
            }
            return connectionString;
        }

        static async Task<bool> BecomesTrueWithinAsync(Func<bool> condition, TimeSpan limit, CancellationToken cancellationToken)
        {
            return await BecomesTrueWithinAsync(() => Task.FromResult(condition()), limit, cancellationToken);
        }

        static async Task<bool> BecomesTrueWithinAsync(Func<Task<bool>> condition, TimeSpan limit, CancellationToken cancellationToken)
        {
            var deadline = DateTime.UtcNow + limit;
            while (DateTime.UtcNow < deadline)
            {
                if (await condition())
                {
                    return true;
                }
                await Task.Delay(100, cancellationToken);
            }
            return await condition();
        }

        /// <summary>
        /// A prerequisite checker with nothing to wait for. Both services wait for the provisioning service only when it is
        /// enabled, and the tests leave it disabled.
        /// </summary>
        sealed class NoPrerequisites : DIGPrerequisiteServiceChecker
        {
            public Task WaitForPrerequisiteServicesIfNeededAsync(string dependentServiceClassName, List<DIGAdapterService> prerequisiteServices, CancellationToken cancellationToken, bool includeCheckForWhetherServicesHaveProcessedAnyData = false) => Task.CompletedTask;
            public Task WaitForPrerequisiteServiceToProcessEntitiesAsync(string dependentServiceClassName, DIGAdapterService prerequisiteService, CancellationToken cancellationToken) => Task.CompletedTask;
        }

        /// <summary>
        /// The real state machine, with everything passed through except <see cref="HandleException"/>, which is recorded: the
        /// real one ends the process on a Fatal exception, and puts the adapter into a waiting state on others.
        /// </summary>
        sealed class RecordingStateMachine : DIGIStateMachine
        {
            readonly DIGStateMachine inner;

            public RecordingStateMachine(DIGStateMachine inner) => this.inner = inner;

            public ConcurrentQueue<Exception> HandledExceptions { get; } = new();

            /// <summary>Called with each exception the service hands the state machine, after it is recorded.</summary>
            public Action<Exception> OnHandleException { get; set; }

            public DIGState CurrentState => inner.CurrentState;
            public string Id => inner.Id;
            public IReadOnlyCollection<DIGStateReason> GetActiveStateReasons() => inner.GetActiveStateReasons();
            public string GetServicesNotYetPausedForDbMaintenance() => inner.GetServicesNotYetPausedForDbMaintenance();
            public string GetServicesNotYetRegistered() => inner.GetServicesNotYetRegistered();
            public IReadOnlyDictionary<string, bool> GetServicePauseStatuses() => inner.GetServicePauseStatuses();
            public void HandleException(Exception exception, NLogLogLevelName logLevel)
            {
                HandledExceptions.Enqueue(exception);
                OnHandleException?.Invoke(exception);
            }
            public Task<bool> IsAdapterDatabaseAccessibleAsync(IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context) => inner.IsAdapterDatabaseAccessibleAsync(context);
            public bool IsStateReasonActive(DIGStateReason stateReason) => inner.IsStateReasonActive(stateReason);
            public void RegisterService(string serviceName, bool participateInDatabaseMaintenancePauses) => inner.RegisterService(serviceName, participateInDatabaseMaintenancePauses);
            public void SetStateReason(DIGStateReason stateReason, bool isActive) => inner.SetStateReason(stateReason, isActive);
            public void UpdateServicePauseStatus(string serviceName, bool isPaused) => inner.UpdateServicePauseStatus(serviceName, isPaused);
        }

        /// <summary>
        /// A device lookup that authorises the test's one device and nothing else. The telemetry service only needs to resolve
        /// its claimed records to a serial number to post them; the lookup's own sources are not what the tests are about.
        /// </summary>
        sealed class FixedDeviceLookup : IDeviceLookup
        {
            readonly DeviceAuthorizationSnapshot snapshot;

            public FixedDeviceLookup(string thirdPartyId, string serialNumber)
            {
                snapshot = new DeviceAuthorizationSnapshot
                {
                    ThirdPartyIdToSerialNoMap = new Dictionary<string, string>(StringComparer.Ordinal) { { thirdPartyId, serialNumber } },
                    UnauthorizedThirdPartyIdToSourceName = new Dictionary<string, string>(StringComparer.Ordinal)
                };
            }

            public Task<DeviceAuthorizationSnapshot> GetDeviceAuthorizationsAsync(CancellationToken cancellationToken) => Task.FromResult(snapshot);

            public void Invalidate()
            {
            }
        }

        /// <summary>
        /// A stand-in for the DIG API, given to the DIG API helper as its HTTP client's handler. Every authentication and token
        /// refresh succeeds, with tokens that stay valid for hours; the data calls (record posts and invalid record
        /// retrievals) do as <see cref="Data"/> says, which a test may change between calls.
        /// </summary>
        public sealed class DigStandIn : HttpMessageHandler
        {
            public const string Endpoint = "https://dig.test.local";

            public static readonly Guid TrackingId = new("22222222-2222-2222-2222-222222222222");

            /// <summary>What a data call's answer is.</summary>
            public enum Behaviour
            {
                /// <summary>Answers successfully: a post with a tracking id, an invalid record retrieval with no records.</summary>
                Succeed,
                /// <summary>Answers HTTP 503 with a body saying the service is unavailable, which the helper retries every second.</summary>
                ServiceUnavailable,
                /// <summary>Answers HTTP 500, which the helper retries after 1, 10, 30 seconds and longer.</summary>
                Fail,
                /// <summary>Holds the request until <see cref="ReleaseGate"/> completes, then answers successfully.</summary>
                SucceedWhenReleased,
                /// <summary>Holds the request until its token is cancelled.</summary>
                Hold,
                /// <summary>Holds the request until <see cref="ReleaseGate"/> completes, then answers HTTP 400, which the helper turns into a failure result without retrying.</summary>
                FailWhenReleased,
                /// <summary>Answers successfully after <see cref="SucceedDelay"/>, as a healthy but not instant call does.</summary>
                SucceedAfterDelay,
            }

            int authCount;
            int refreshCount;
            int dataCount;
            int data = (int)Behaviour.Succeed;
            int rejectAuthentication;
            int invalidRecordPagesLeft;
            long nextResultKey;

            /// <summary>What the data calls do, once <see cref="NextData"/> is empty. Settable, so that a test can change it between calls.</summary>
            public Behaviour Data
            {
                get => (Behaviour)Volatile.Read(ref data);
                set => Volatile.Write(ref data, (int)value);
            }

            /// <summary>What the next data calls do, one entry per request, before <see cref="Data"/> applies.</summary>
            public ConcurrentQueue<Behaviour> NextData { get; } = new();

            /// <summary>How long <see cref="Behaviour.SucceedAfterDelay"/> takes to answer.</summary>
            public TimeSpan SucceedDelay { get; set; } = TimeSpan.FromSeconds(2);

            /// <summary>Whether an authentication or token refresh is answered HTTP 401, so that a login gives up.</summary>
            public bool RejectAuthentication
            {
                get => Volatile.Read(ref rejectAuthentication) == 1;
                set => Volatile.Write(ref rejectAuthentication, value ? 1 : 0);
            }

            /// <summary>
            /// How many of the next successful invalid record retrievals carry one invalid record each (for the device
            /// <see cref="InvalidRecordSerialNumber"/>), with a next result key; the ones after carry none.
            /// </summary>
            public int InvalidRecordPagesLeft
            {
                get => Volatile.Read(ref invalidRecordPagesLeft);
                set => Volatile.Write(ref invalidRecordPagesLeft, value);
            }

            /// <summary>The serial number in the invalid records the stand-in answers with, so that a test can find and remove them.</summary>
            public string InvalidRecordSerialNumber { get; set; } = "G9DTEST";

            /// <summary>
            /// The key before the first one the stand-in answers with: each page's key is one above the one before, and its next
            /// key 1000 above its key. Set beyond int.MaxValue to answer with 64-bit keys, as DIG may.
            /// </summary>
            public long InvalidRecordKeyStart
            {
                get => Interlocked.Read(ref nextResultKey);
                set => Interlocked.Exchange(ref nextResultKey, value);
            }

            /// <summary>The CurrentNumberOfInvalidRecords a page of invalid records reports (each page carries one record).</summary>
            public long InvalidRecordReportedCount { get; set; } = 1;

            /// <summary>The NextResultKey each invalid record request carried, null if it carried none, in the order received.</summary>
            public ConcurrentQueue<long?> InvalidRecordRequestKeys { get; } = new();

            public int AuthCount => Volatile.Read(ref authCount);
            public int RefreshCount => Volatile.Read(ref refreshCount);

            /// <summary>How many data requests the stand-in has received, each attempt of a call counted.</summary>
            public int DataCount => Volatile.Read(ref dataCount);

            /// <summary>Releases the requests that <see cref="Behaviour.SucceedWhenReleased"/> holds, and any after.</summary>
            public TaskCompletionSource ReleaseGate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var path = request.RequestUri!.AbsolutePath;
                if (path.Contains("refresh-token"))
                {
                    Interlocked.Increment(ref refreshCount);
                    return RejectAuthentication ? Json(HttpStatusCode.Unauthorized, "{\"Error\":[\"Simulated rejection\"]}") : Json(HttpStatusCode.OK, AuthJson());
                }
                if (path.Contains("authenticate"))
                {
                    Interlocked.Increment(ref authCount);
                    return RejectAuthentication ? Json(HttpStatusCode.Unauthorized, "{\"Error\":[\"Simulated rejection\"]}") : Json(HttpStatusCode.OK, AuthJson());
                }
                if (path.Contains("/invalidrecords") || path.Contains("/records"))
                {
                    Interlocked.Increment(ref dataCount);
                    var isInvalidRecords = path.Contains("/invalidrecords");
                    if (isInvalidRecords)
                    {
                        long? requestedKey = null;
                        foreach (var parameter in request.RequestUri.Query.TrimStart('?').Split('&'))
                        {
                            if (parameter.StartsWith("NextResultKey=", StringComparison.Ordinal))
                            {
                                requestedKey = long.Parse(parameter["NextResultKey=".Length..], CultureInfo.InvariantCulture);
                            }
                        }
                        InvalidRecordRequestKeys.Enqueue(requestedKey);
                    }
                    var behaviour = NextData.TryDequeue(out var next) ? next : Data;
                    switch (behaviour)
                    {
                        case Behaviour.Succeed:
                            return Json(HttpStatusCode.OK, SuccessBody(isInvalidRecords));
                        case Behaviour.ServiceUnavailable:
                            return Json(HttpStatusCode.ServiceUnavailable, "{\"Error\":[\"Service is unavailable\"]}");
                        case Behaviour.Fail:
                            return Json(HttpStatusCode.InternalServerError, "{\"Error\":[\"Simulated failure\"]}");
                        case Behaviour.SucceedWhenReleased:
                            await ReleaseGate.Task.WaitAsync(cancellationToken);
                            return Json(HttpStatusCode.OK, SuccessBody(isInvalidRecords));
                        case Behaviour.Hold:
                            await Task.Delay(Timeout.Infinite, cancellationToken);
                            throw new InvalidOperationException("Unreachable.");
                        case Behaviour.FailWhenReleased:
                            await ReleaseGate.Task.WaitAsync(cancellationToken);
                            return Json(HttpStatusCode.BadRequest, "{\"Error\":[\"Simulated rejection of the records\"]}");
                        case Behaviour.SucceedAfterDelay:
                            await Task.Delay(SucceedDelay, cancellationToken);
                            return Json(HttpStatusCode.OK, SuccessBody(isInvalidRecords));
                        default:
                            throw new ArgumentOutOfRangeException(nameof(Data));
                    }
                }
                return Json(HttpStatusCode.InternalServerError, "{\"Error\":[\"unexpected path\"]}");
            }

            /// <summary>
            /// A successful answer: a post's tracking id, or a page of invalid records, with one record while
            /// <see cref="InvalidRecordPagesLeft"/> lasts and none after.
            /// </summary>
            string SuccessBody(bool isInvalidRecords)
            {
                if (!isInvalidRecords)
                {
                    return "{\"data\":\"" + TrackingId + "\"}";
                }
                if (Interlocked.Decrement(ref invalidRecordPagesLeft) < 0)
                {
                    Interlocked.Increment(ref invalidRecordPagesLeft);
                    return "{\"data\":{\"nextResultKey\":null,\"currentResultKey\":null,\"totalNumberOfInvalidRecords\":0,\"currentNumberOfInvalidRecords\":0,\"invalidRecords\":[]}}";
                }
                var key = Interlocked.Increment(ref nextResultKey);
                var timeStamp = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
                var invalidRecord = "{\"baseRecord\":{\"Type\":\"GpsRecord\",\"SerialNo\":\"" + InvalidRecordSerialNumber + "\",\"DateTime\":\"" + timeStamp + "\",\"GeotabGUID\":\"" + Guid.NewGuid() + "\"}," +
                    "\"cause\":\"Simulated invalid record\",\"timeStamp\":\"" + timeStamp + "\",\"userId\":\"test\"}";
                return "{\"data\":{\"nextResultKey\":" + (key + 1000) + ",\"currentResultKey\":" + key + ",\"totalNumberOfInvalidRecords\":1,\"currentNumberOfInvalidRecords\":" + InvalidRecordReportedCount + ",\"invalidRecords\":[" + invalidRecord + "]}}";
            }

            static string AuthJson()
            {
                var now = DateTime.UtcNow;
                return "{\"data\":{\"authenticated\":true," +
                       "\"bearerToken\":{\"tokenString\":\"bearer-1\",\"expires\":\"" + (now + TimeSpan.FromHours(10)).ToString("o", CultureInfo.InvariantCulture) + "\"}," +
                       "\"refreshToken\":{\"tokenString\":\"refresh-1\",\"expires\":\"" + (now + TimeSpan.FromHours(20)).ToString("o", CultureInfo.InvariantCulture) + "\"}}}";
            }

            static HttpResponseMessage Json(HttpStatusCode status, string body) =>
                new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }

        /// <summary>
        /// The invalid records cursor, as the database holds it.
        /// </summary>
        sealed class CursorRow
        {
            public int Id { get; set; }
            public long NextResultKey { get; set; }
            public DateTime LastUpdatedUtc { get; set; }
        }

        /// <summary>
        /// One service under test, with its rows in the database, the real awaiter and state machine, and the real DIG API
        /// helper logged in to the stand-in.
        /// </summary>
        sealed class Harness : IAsyncDisposable
        {
            readonly string provider;
            readonly string connectionString;
            readonly BackgroundService service;
            readonly AdapterStopTokens stopTokens;
            readonly CursorRow cursorBefore;
            readonly CancellationTokenSource hostStoppingTokenSource = new();
            Task run;

            Harness(string provider, string connectionString, string serviceName, string thirdPartyId, string serialNumber, CursorRow cursorBefore, DIGStateMachine stateMachine, RecordingStateMachine recordingStateMachine, BackgroundService service, AdapterStopTokens stopTokens, DIGAPIHelper helper)
            {
                this.provider = provider;
                this.connectionString = connectionString;
                ServiceName = serviceName;
                ThirdPartyId = thirdPartyId;
                SerialNumber = serialNumber;
                this.cursorBefore = cursorBefore;
                Helper = helper;
                StateMachine = stateMachine;
                RecordingStateMachine = recordingStateMachine;
                this.service = service;
                this.stopTokens = stopTokens;
            }

            public string ServiceName { get; }

            /// <summary>The ThirdPartyId of the telemetry test's device, which every queue row it adds carries.</summary>
            public string ThirdPartyId { get; }

            /// <summary>The serial number of the test's device, which the invalid records the stand-in answers with carry too.</summary>
            public string SerialNumber { get; }

            /// <summary>The invalid records cursor as the test found it, or null if the table held none.</summary>
            public CursorRow CursorBefore => cursorBefore;

            /// <summary>What the service has handed its service tracker to record as metrics, in the order received.</summary>
            public ConcurrentQueue<(int LastBatchSize, int SuccessCount, int FailureCount)> TrackedMetrics { get; init; } = new();

            /// <summary>The DIG API helper the service calls through, logged in to the stand-in.</summary>
            public DIGAPIHelper Helper { get; }

            /// <summary>
            /// Logs the helper in again as the Orchestrator does, expecting the login to give up (the stand-in rejects it), so that
            /// the helper's calls then fail at once with a DIGLoginFailedException, which no retry policy retries.
            /// </summary>
            public async Task LogInAndGiveUpAsync(CancellationToken cancellationToken)
            {
                await Assert.ThrowsAsync<DIGLoginFailedException>(() => Helper.AuthenticateDIGAPIAsync(DigStandIn.Endpoint, "user", "password", cancellationToken));
            }

            /// <summary>The real state machine, which the maintenance service would ask.</summary>
            public DIGStateMachine StateMachine { get; }

            /// <summary>The state machine the service and its awaiter are given.</summary>
            public RecordingStateMachine RecordingStateMachine { get; }

            public bool IsMarkedPaused() => StateMachine.GetServicePauseStatuses().TryGetValue(ServiceName, out var paused) && paused;
            public bool IsWaitedFor() => StateMachine.GetServicesNotYetPausedForDbMaintenance().Split(", ").Contains(ServiceName);

            /// <summary>Whether the service counts as paused, so that maintenance no longer waits for it.</summary>
            public bool IsCountedAsPaused() => IsMarkedPaused() && !IsWaitedFor();

            /// <summary>Starts or ends maintenance, as the maintenance service does.</summary>
            public void SetMaintenance(bool inProgress) => StateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, inProgress);

            /// <param name="recordCount">For the telemetry service, how many GPS queue rows to add for the test's device.</param>
            /// <param name="maintenanceCheckInterval">The awaiter's <c>PausableWaitMaintenanceCheckInterval</c>, if not its default.</param>
            /// <param name="digCallFirstCheckDelay">The awaiter's <c>DIGCallFirstMaintenanceCheckDelay</c>, if not its default.</param>
            public static async Task<Harness> CreateAsync(string serviceName, string provider, string connectionString, DigStandIn standIn, CancellationToken cancellationToken, int recordCount = 1, TimeSpan? maintenanceCheckInterval = null, TimeSpan? digCallFirstCheckDelay = null)
            {
                var thirdPartyId = $"digpausetest-{Guid.NewGuid().ToString("N")[..12]}";
                var serialNumber = "G9D" + thirdPartyId[^9..].ToUpperInvariant();
                standIn.InvalidRecordSerialNumber = serialNumber;
                CursorRow cursorBefore = null;
                if (serviceName == nameof(TelemetryDataService))
                {
                    await SeedTelemetryAsync(provider, connectionString, thirdPartyId, recordCount);
                }
                else
                {
                    cursorBefore = await CheckInvalidRecordTablesAsync(provider, connectionString);
                }

                var stateMachine = new DIGStateMachine(Mock.Of<IDIGAdapterConfiguration>(), [new ServiceOptions { ServiceName = serviceName, PauseForDatabaseMaintenance = true }]);
                stateMachine.SetStateReason(DIGStateReason.ApplicationNotInitialized, false);
                stateMachine.RegisterService(serviceName, true);
                var recordingStateMachine = new RecordingStateMachine(stateMachine);

                var helper = new DIGAPIHelper(new DIGExceptionHelper(), rateLimiter: null, httpClient: new HttpClient(standIn, disposeHandler: false));
                await helper.AuthenticateDIGAPIAsync(DigStandIn.Endpoint, "user", "password", cancellationToken);

                // Only the GPS queue is read. The provisioning service stays disabled, so that neither service waits for it.
                var configuration = new Mock<IDIGAdapterConfiguration>();
                configuration.Setup(adapterConfiguration => adapterConfiguration.TimeoutSecondsForDIGTasks).Returns(30);
                configuration.Setup(adapterConfiguration => adapterConfiguration.EnableGpsRecords).Returns(true);
                configuration.Setup(adapterConfiguration => adapterConfiguration.TelemetryDataServiceBatchSizePerType).Returns(Math.Max(recordCount, 100));
                configuration.Setup(adapterConfiguration => adapterConfiguration.TelemetryDataServiceMaxClaimAttempts).Returns(10);
                configuration.Setup(adapterConfiguration => adapterConfiguration.TelemetryDataServiceIntervalSeconds).Returns(1);
                configuration.Setup(adapterConfiguration => adapterConfiguration.InvalidRecordRetrievalServiceBatchSize).Returns(100);
                configuration.Setup(adapterConfiguration => adapterConfiguration.InvalidRecordRetrievalServiceIntervalSeconds).Returns(1);
                var trackedMetrics = new ConcurrentQueue<(int LastBatchSize, int SuccessCount, int FailureCount)>();
                var serviceTracker = new Mock<DIGServiceTracker>();
                serviceTracker
                    .Setup(tracker => tracker.UpdateDbOServiceTrackingRecordWithMetricsAsync(It.IsAny<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>(), It.IsAny<DIGAdapterService>(),
                        It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>()))
                    .Callback<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>, DIGAdapterService, DateTime, int, int, int>(
                        (context, digAdapterService, entitiesLastProcessedUtc, lastBatchSize, successCount, failureCount) => trackedMetrics.Enqueue((lastBatchSize, successCount, failureCount)))
                    .Returns(Task.CompletedTask);

                var stopTokens = new AdapterStopTokens();
                BackgroundService service;
                if (serviceName == nameof(TelemetryDataService))
                {
                    var awaiter = new global::GeotabDIGAdapter.BackgroundServiceAwaiter<TelemetryDataService>(new NoPrerequisites(), recordingStateMachine);
                    if (maintenanceCheckInterval.HasValue)
                    {
                        awaiter.PausableWaitMaintenanceCheckInterval = maintenanceCheckInterval.Value;
                    }
                    if (digCallFirstCheckDelay.HasValue)
                    {
                        awaiter.DIGCallFirstMaintenanceCheckDelay = digCallFirstCheckDelay.Value;
                    }
                    service = new TelemetryDataService(configuration.Object, stopTokens, new DIGAdapterDatabaseObjectNames(), Mock.Of<DIGAdapterEnvironment>(),
                        awaiter, new ExceptionHelper(), helper, new FixedDeviceLookup(thirdPartyId, serialNumber), serviceTracker.Object, recordingStateMachine,
                        CreateContext(provider, connectionString),
                        Persister<DbGdaQGpsRecord>(), Persister<DbGdaQGpsRecordFail>(),
                        Persister<DbGdaQAccelerationRecord>(), Persister<DbGdaQAccelerationRecordFail>(),
                        Persister<DbGdaQBinaryRecord>(), Persister<DbGdaQBinaryRecordFail>(),
                        Persister<DbGdaQBluetoothRecord>(), Persister<DbGdaQBluetoothRecordFail>(),
                        Persister<DbGdaQDriverChangeRecord>(), Persister<DbGdaQDriverChangeRecordFail>(),
                        Persister<DbGdaQGenericFaultRecord>(), Persister<DbGdaQGenericFaultRecordFail>(),
                        Persister<DbGdaQGenericStatusRecord>(), Persister<DbGdaQGenericStatusRecordFail>(),
                        Persister<DbGdaQJ1708FaultRecord>(), Persister<DbGdaQJ1708FaultRecordFail>(),
                        Persister<DbGdaQJ1939FaultRecord>(), Persister<DbGdaQJ1939FaultRecordFail>(),
                        Persister<DbGdaQObdiiFaultRecord>(), Persister<DbGdaQObdiiFaultRecordFail>(),
                        Persister<DbGdaQVinRecord>(), Persister<DbGdaQVinRecordFail>(),
                        new DbGdaQGpsRecordDIGGpsRecordEntityMapper(),
                        new DbGdaQAccelerationRecordDIGAccelerationRecordEntityMapper(),
                        new DbGdaQBinaryRecordDIGBinaryRecordEntityMapper(),
                        new DbGdaQBluetoothRecordDIGBluetoothRecordEntityMapper(),
                        new DbGdaQDriverChangeRecordDIGDriverChangeRecordEntityMapper(),
                        new DbGdaQGenericFaultRecordDIGGenericFaultRecordEntityMapper(),
                        new DbGdaQGenericStatusRecordDIGGenericStatusRecordEntityMapper(),
                        new DbGdaQJ1708FaultRecordDIGJ1708FaultRecordEntityMapper(),
                        new DbGdaQJ1939FaultRecordDIGJ1939FaultRecordEntityMapper(),
                        new DbGdaQObdiiFaultRecordDIGObdiiFaultRecordEntityMapper(),
                        new DbGdaQVinRecordDIGVinRecordEntityMapper(),
                        new DbGdaQGpsRecordDbGdaQGpsRecordFailEntityMapper(),
                        new DbGdaQAccelerationRecordDbGdaQAccelerationRecordFailEntityMapper(),
                        new DbGdaQBinaryRecordDbGdaQBinaryRecordFailEntityMapper(),
                        new DbGdaQBluetoothRecordDbGdaQBluetoothRecordFailEntityMapper(),
                        new DbGdaQDriverChangeRecordDbGdaQDriverChangeRecordFailEntityMapper(),
                        new DbGdaQGenericFaultRecordDbGdaQGenericFaultRecordFailEntityMapper(),
                        new DbGdaQGenericStatusRecordDbGdaQGenericStatusRecordFailEntityMapper(),
                        new DbGdaQJ1708FaultRecordDbGdaQJ1708FaultRecordFailEntityMapper(),
                        new DbGdaQJ1939FaultRecordDbGdaQJ1939FaultRecordFailEntityMapper(),
                        new DbGdaQObdiiFaultRecordDbGdaQObdiiFaultRecordFailEntityMapper(),
                        new DbGdaQVinRecordDbGdaQVinRecordFailEntityMapper());
                }
                else
                {
                    var awaiter = new global::GeotabDIGAdapter.BackgroundServiceAwaiter<InvalidRecordRetrievalService>(new NoPrerequisites(), recordingStateMachine);
                    if (maintenanceCheckInterval.HasValue)
                    {
                        awaiter.PausableWaitMaintenanceCheckInterval = maintenanceCheckInterval.Value;
                    }
                    if (digCallFirstCheckDelay.HasValue)
                    {
                        awaiter.DIGCallFirstMaintenanceCheckDelay = digCallFirstCheckDelay.Value;
                    }
                    service = new InvalidRecordRetrievalService(configuration.Object, stopTokens, Mock.Of<DIGAdapterEnvironment>(),
                        awaiter, new ExceptionHelper(), helper, serviceTracker.Object, recordingStateMachine,
                        CreateContext(provider, connectionString),
                        Persister<DbGdaDIGInvalidRecord>(), Persister<DbGdaDIGInvalidRecordsCursor>());
                }
                return new Harness(provider, connectionString, serviceName, thirdPartyId, serialNumber, cursorBefore, stateMachine, recordingStateMachine, service, stopTokens, helper) { TrackedMetrics = trackedMetrics };
            }

            static GenericEntityPersister<T> Persister<T>() where T : class, IDbEntity => new(new EntityPersistenceLogger());

            /// <summary>
            /// Runs the service's <c>ExecuteAsync</c>, as the host does, with the host's stopping token.
            /// </summary>
            public void Start()
            {
                var executeAsync = typeof(BackgroundService).GetMethod("ExecuteAsync", BindingFlags.Instance | BindingFlags.NonPublic);
                run = (Task)executeAsync.Invoke(service, [hostStoppingTokenSource.Token]);
            }

            /// <summary>
            /// Signals the adapter's stop, as the adapter does when it begins to stop, without waiting.
            /// </summary>
            public void SignalStop() => stopTokens.SignalStop();

            /// <summary>
            /// Waits for the service to end, after a stop, and checks that it ended as at a stop: cancelled, or without an exception.
            /// </summary>
            public async Task WaitForEndAsync(CancellationToken cancellationToken)
            {
                if (run != null)
                {
                    var exception = await Record.ExceptionAsync(() => run.WaitAsync(EndTimeout, cancellationToken));
                    Assert.True(exception == null || exception is OperationCanceledException, $"{ServiceName} did not end within {EndTimeout.TotalSeconds} seconds of the stop, or ended with {exception?.GetType().Name}: {exception?.Message}");
                }
            }

            /// <summary>
            /// Stops the service as the adapter does, and waits for it to end.
            /// </summary>
            public async Task StopAsync(CancellationToken cancellationToken)
            {
                stopTokens.SignalStop();
                await WaitForEndAsync(cancellationToken);
            }

            /// <summary>
            /// How many of the test's rows are still in the GPS queue.
            /// </summary>
            public async Task<int> CountQueueRowsAsync()
            {
                using var connection = OpenConnection(provider, connectionString);
                return await connection.ExecuteScalarAsync<int>(Sql(provider,
                    @"SELECT COUNT(*) FROM gda.""Q_GpsRecords"" WHERE ""ThirdPartyId"" = @ThirdPartyId;",
                    "SELECT COUNT(*) FROM [gda].[Q_GpsRecords] WHERE ThirdPartyId = @ThirdPartyId;"),
                    new { ThirdPartyId });
            }

            /// <summary>
            /// How many of the test's rows in the GPS queue are claimed.
            /// </summary>
            public async Task<int> CountClaimedQueueRowsAsync()
            {
                using var connection = OpenConnection(provider, connectionString);
                return await connection.ExecuteScalarAsync<int>(Sql(provider,
                    @"SELECT COUNT(*) FROM gda.""Q_GpsRecords"" WHERE ""ThirdPartyId"" = @ThirdPartyId AND ""ProcessingStatus"" = 1;",
                    "SELECT COUNT(*) FROM [gda].[Q_GpsRecords] WHERE ThirdPartyId = @ThirdPartyId AND ProcessingStatus = 1;"),
                    new { ThirdPartyId });
            }

            /// <summary>
            /// How many of the test's rows have been moved to the GPS fail table.
            /// </summary>
            public async Task<int> CountFailRowsAsync()
            {
                using var connection = OpenConnection(provider, connectionString);
                return await connection.ExecuteScalarAsync<int>(Sql(provider,
                    @"SELECT COUNT(*) FROM gda.""Q_GpsRecordsFail"" WHERE ""ThirdPartyId"" = @ThirdPartyId;",
                    "SELECT COUNT(*) FROM [gda].[Q_GpsRecordsFail] WHERE ThirdPartyId = @ThirdPartyId;"),
                    new { ThirdPartyId });
            }

            /// <summary>
            /// How many invalid records the service has stored for the test's device.
            /// </summary>
            public async Task<int> CountInvalidRecordsAsync()
            {
                using var connection = OpenConnection(provider, connectionString);
                return await connection.ExecuteScalarAsync<int>(Sql(provider,
                    @"SELECT COUNT(*) FROM gda.""DIGInvalidRecords"" WHERE ""SerialNo"" = @SerialNumber;",
                    "SELECT COUNT(*) FROM [gda].[DIGInvalidRecords] WHERE SerialNo = @SerialNumber;"),
                    new { SerialNumber });
            }

            /// <summary>
            /// The invalid records cursor, or null if the table holds none.
            /// </summary>
            public async Task<CursorRow> GetCursorAsync()
            {
                using var connection = OpenConnection(provider, connectionString);
                return await ReadCursorAsync(provider, connection);
            }

            static async Task<CursorRow> ReadCursorAsync(string provider, IDbConnection connection)
            {
                var rows = (await connection.QueryAsync<CursorRow>(Sql(provider,
                    @"SELECT ""id"" AS ""Id"", ""NextResultKey"", ""LastUpdatedUtc"" FROM gda.""DIGInvalidRecordsCursor"" ORDER BY ""id"";",
                    "SELECT id AS Id, NextResultKey, LastUpdatedUtc FROM [gda].[DIGInvalidRecordsCursor] ORDER BY id;"))).ToList();
                Assert.True(rows.Count <= 1, $"The invalid records cursor table holds {rows.Count} rows; the service expects at most one. Point the tests at a scratch database.");
                return rows.SingleOrDefault();
            }

            /// <summary>
            /// Adds <paramref name="recordCount"/> claimable GPS queue rows for the test's device, after checking that the queue
            /// holds nothing the service would take too.
            /// </summary>
            static async Task SeedTelemetryAsync(string provider, string connectionString, string thirdPartyId, int recordCount)
            {
                using var connection = OpenConnection(provider, connectionString);
                var queued = await connection.ExecuteScalarAsync<long>(Sql(provider,
                    @"SELECT COUNT(*) FROM gda.""Q_GpsRecords"";",
                    "SELECT COUNT(*) FROM [gda].[Q_GpsRecords];"));
                Assert.True(queued == 0, $"The GPS queue holds {queued} record(s), which the service would claim too. Point the tests at a scratch database.");

                var createdUtc = DateTime.SpecifyKind(DateTime.UtcNow.AddMinutes(-1), DateTimeKind.Unspecified);
                var firstDateTime = createdUtc.AddMinutes(-10);
                await connection.ExecuteAsync(Sql(provider,
                    @"INSERT INTO gda.""Q_GpsRecords"" (""ThirdPartyId"", ""DateTime"", ""Latitude"", ""Longitude"", ""RecordCreationTimeUtc"", ""RecordLastChangedUtc"")
                      SELECT @ThirdPartyId, @FirstDateTime + (n * interval '1 second'), 43.45, -79.68, @CreatedUtc, @CreatedUtc FROM generate_series(1, @RecordCount) AS n;",
                    @"INSERT INTO [gda].[Q_GpsRecords] (ThirdPartyId, [DateTime], Latitude, Longitude, RecordCreationTimeUtc, RecordLastChangedUtc)
                      SELECT TOP (@RecordCount) @ThirdPartyId, DATEADD(SECOND, n, @FirstDateTime), 43.45, -79.68, @CreatedUtc, @CreatedUtc
                      FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) AS numbers;"),
                    new { ThirdPartyId = thirdPartyId, RecordCount = recordCount, FirstDateTime = firstDateTime, CreatedUtc = createdUtc });
            }

            /// <summary>
            /// Checks that the invalid records table holds nothing, as in a scratch database, and returns the cursor as found, to
            /// be put back afterwards.
            /// </summary>
            static async Task<CursorRow> CheckInvalidRecordTablesAsync(string provider, string connectionString)
            {
                using var connection = OpenConnection(provider, connectionString);
                var invalidRecords = await connection.ExecuteScalarAsync<long>(Sql(provider,
                    @"SELECT COUNT(*) FROM gda.""DIGInvalidRecords"";",
                    "SELECT COUNT(*) FROM [gda].[DIGInvalidRecords];"));
                Assert.True(invalidRecords == 0, $"The invalid records table holds {invalidRecords} record(s), and the tests move its cursor. Point the tests at a scratch database.");
                return await ReadCursorAsync(provider, connection);
            }

            public async ValueTask DisposeAsync()
            {
                if (run != null && !run.IsCompleted)
                {
                    stopTokens.SignalStop();
                    await Record.ExceptionAsync(() => run.WaitAsync(EndTimeout));
                }
                using (var connection = OpenConnection(provider, connectionString))
                {
                    if (ServiceName == nameof(TelemetryDataService))
                    {
                        foreach (var (postgreSqlTable, sqlServerTable) in new[]
                        {
                            (@"gda.""Q_GpsRecords""", "[gda].[Q_GpsRecords]"),
                            (@"gda.""Q_GpsRecordsFail""", "[gda].[Q_GpsRecordsFail]"),
                        })
                        {
                            await connection.ExecuteAsync(Sql(provider,
                                $@"DELETE FROM {postgreSqlTable} WHERE ""ThirdPartyId"" = @ThirdPartyId;",
                                $"DELETE FROM {sqlServerTable} WHERE ThirdPartyId = @ThirdPartyId;"),
                                new { ThirdPartyId });
                        }
                    }
                    else
                    {
                        await connection.ExecuteAsync(Sql(provider,
                            @"DELETE FROM gda.""DIGInvalidRecords"" WHERE ""SerialNo"" = @SerialNumber;",
                            "DELETE FROM [gda].[DIGInvalidRecords] WHERE SerialNo = @SerialNumber;"),
                            new { SerialNumber });
                        if (cursorBefore == null)
                        {
                            await connection.ExecuteAsync(Sql(provider,
                                @"DELETE FROM gda.""DIGInvalidRecordsCursor"";",
                                "DELETE FROM [gda].[DIGInvalidRecordsCursor];"));
                        }
                        else
                        {
                            // Typed as datetime2, so that SQL Server gets the value back to the tick rather than rounded to datetime.
                            var parameters = new DynamicParameters();
                            parameters.Add("Id", cursorBefore.Id);
                            parameters.Add("NextResultKey", cursorBefore.NextResultKey);
                            parameters.Add("LastUpdatedUtc", DateTime.SpecifyKind(cursorBefore.LastUpdatedUtc, DateTimeKind.Unspecified), DbType.DateTime2);
                            await connection.ExecuteAsync(Sql(provider,
                                @"UPDATE gda.""DIGInvalidRecordsCursor"" SET ""NextResultKey"" = @NextResultKey, ""LastUpdatedUtc"" = @LastUpdatedUtc WHERE ""id"" = @Id;",
                                "UPDATE [gda].[DIGInvalidRecordsCursor] SET NextResultKey = @NextResultKey, LastUpdatedUtc = @LastUpdatedUtc WHERE id = @Id;"),
                                parameters);
                        }
                    }
                }
                stopTokens.Dispose();
                hostStoppingTokenSource.Dispose();
            }
        }
    }
}
