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
using MyGeotabAPIAdapter.Exceptions;
using MyGeotabAPIAdapter.Logging;
using MyGeotabAPIAdapter.MyAdminAPI;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Tests.GeotabDIGAdapter.Core.MyAdminAPI.MyAdminAPIHelperDataPathCancellationTests;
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
    /// A Geotab DIG Adapter service in the middle of a MyAdmin call that MyAdmin keeps failing stays inside the MyAdmin API
    /// helper's retries, which go on for as long as the failure does. Unless the service counts as paused for database
    /// maintenance while it is there, the maintenance service waits for it until its time limit and then abandons its run.
    /// The tests run the two services that call MyAdmin while they take part in the pause, <see cref="DeviceDIGReadinessService"/>
    /// and <see cref="DeviceProvisioningService"/>, each with the real <see cref="GeotabDIGAdapter.BackgroundServiceAwaiter{T}"/> and the real
    /// <see cref="GeotabDIGAdapter.StateMachine{T}"/>, which the maintenance service asks which services it is still waiting for. The state
    /// machine is wrapped so that the exceptions the service hands it are recorded rather than acted on: the real one ends
    /// the process on a Fatal one. The calls go through the real <see cref="MyAdminAPIHelper"/> and MyAdmin API client to a
    /// local stand-in for MyAdmin (<see cref="MyAdminStandIn"/>). Besides the pause itself, the tests check that the service
    /// writes nothing to the adapter database while it counts as paused: not a result that comes back, not the mark that a
    /// provisioning request was sent or its clearing, and not the release of a claim after a failure.
    /// <para>
    /// Opt-in, because each test needs a database it may change: set GEOTABDIGADAPTER_TEST_POSTGRESQL_CONNECTIONSTRING
    /// and/or GEOTABDIGADAPTER_TEST_SQLSERVER_CONNECTIONSTRING to the connection string of a scratch database holding the
    /// current gda schema. Without a connection string, a test is skipped. A test refuses to run if the table its service
    /// reads holds any row the service would take too. It adds rows with ThirdPartyIds of its own, and deletes every row
    /// carrying them afterwards.
    /// </para>
    /// </summary>
    [Collection(nameof(DIGOrchestratorStopTestCollection))]
    public class DIGMyAdminCallMaintenancePauseDatabaseTests
    {
        // The readiness look-up's first retries come 1 second, then 10 seconds, after an HTTP 500; a provisioning request's
        // 5 seconds, then 10 seconds, after an HTTP 429.
        static readonly TimeSpan InRetriesTimeout = TimeSpan.FromSeconds(30);
        static readonly TimeSpan PausedTimeout = TimeSpan.FromSeconds(10);
        static readonly TimeSpan EndTimeout = TimeSpan.FromSeconds(40);
        // How long a test watches for a write that must not happen during maintenance.
        static readonly TimeSpan HeldWindow = TimeSpan.FromSeconds(3);
        // How long a write that waited for maintenance may take once maintenance ends: the hold checks every 5 seconds.
        static readonly TimeSpan AfterMaintenanceTimeout = TimeSpan.FromSeconds(20);
        // How long the next login attempt may take while the helper's re-login retries: its waits rise to 30 seconds.
        static readonly TimeSpan NextLoginTimeout = TimeSpan.FromSeconds(45);

        public static TheoryData<string, string> ServicesAndProviders => new()
        {
            { nameof(DeviceDIGReadinessService), "PostgreSQL" },
            { nameof(DeviceDIGReadinessService), "SQLServer" },
            { nameof(DeviceProvisioningService), "PostgreSQL" },
            { nameof(DeviceProvisioningService), "SQLServer" },
        };

        public static TheoryData<string> Providers => new() { "PostgreSQL", "SQLServer" };

        /// <summary>
        /// Repro: maintenance starts while the service is inside the retries of a MyAdmin call; the service must count as
        /// paused, so that the maintenance service no longer waits for it.
        /// </summary>
        [Theory(Timeout = 120000)]
        [MemberData(nameof(ServicesAndProviders))]
        public async Task WhileRetryingAMyAdminCall_MaintenanceStarts_TheServiceCountsAsPaused(string serviceName, string provider)
        {
            var testToken = TestContext.Current.CancellationToken;
            var connectionString = DigConnectionStringOrSkip(provider);
            using var standIn = serviceName == nameof(DeviceDIGReadinessService)
                ? new MyAdminStandIn { DeviceDatabaseNames = MyAdminStandIn.Behaviour.Fail }
                : new MyAdminStandIn { Data = MyAdminStandIn.Behaviour.Status, StatusCode = 429, StatusBody = MyAdminStandIn.RateLimitBody };
            await using var harness = await Harness.CreateAsync(serviceName, provider, connectionString, standIn, testToken);

            harness.Start();
            try
            {
                Assert.True(await BecomesTrueWithinAsync(() => standIn.DataCount >= 2, InRetriesTimeout, testToken),
                    $"{serviceName} did not reach the retries of its MyAdmin call within {InRetriesTimeout.TotalSeconds} seconds ({standIn.DataCount} request(s)).");
                Assert.False(harness.IsMarkedPaused(), "The service was marked paused before maintenance started.");

                harness.StateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, true);
                var paused = await BecomesTrueWithinAsync(harness.IsCountedAsPaused, PausedTimeout, testToken);

                Assert.True(paused, $"Maintenance was still waiting for {serviceName} {PausedTimeout.TotalSeconds} seconds after it started, while the service retried its MyAdmin call ({standIn.DataCount} request(s)).");
            }
            finally
            {
                harness.StateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, false);
                await harness.StopAsync(testToken);
            }
        }

        /// <summary>
        /// F1: the readiness look-up's answer comes back during maintenance, after the service counted as paused. Processing
        /// it writes to every row of the batch, so nothing is written until maintenance ends; then the row is updated.
        /// </summary>
        [Theory(Timeout = 120000)]
        [MemberData(nameof(Providers))]
        public async Task Readiness_AnAnswerDuringMaintenance_IsWrittenOnlyOnceMaintenanceEnds(string provider)
        {
            var testToken = TestContext.Current.CancellationToken;
            var connectionString = DigConnectionStringOrSkip(provider);
            using var standIn = new MyAdminStandIn { DeviceDatabaseNames = MyAdminStandIn.Behaviour.SucceedWhenReleased };
            await using var harness = await Harness.CreateAsync(nameof(DeviceDIGReadinessService), provider, connectionString, standIn, testToken);
            var lastChangedBefore = await harness.GetRecordLastChangedUtcAsync();

            harness.Start();
            try
            {
                Assert.True(await BecomesTrueWithinAsync(() => standIn.DataCount >= 1, InRetriesTimeout, testToken), "The service did not call MyAdmin.");
                harness.SetMaintenance(true);
                Assert.True(await BecomesTrueWithinAsync(harness.IsCountedAsPaused, PausedTimeout, testToken), "The service did not count as paused during its call.");

                standIn.LaterAuthGate.SetResult();
                await Task.Delay(HeldWindow, testToken);
                Assert.Equal(lastChangedBefore, await harness.GetRecordLastChangedUtcAsync());
                Assert.True(harness.IsCountedAsPaused(), "The service stopped counting as paused during maintenance, once MyAdmin answered.");

                harness.SetMaintenance(false);
                Assert.True(await BecomesTrueWithinAsync(async () => await harness.GetRecordLastChangedUtcAsync() != lastChangedBefore, AfterMaintenanceTimeout, testToken),
                    "The answer was not written once maintenance ended.");
                Assert.Empty(harness.RecordingStateMachine.HandledExceptions);
            }
            finally
            {
                harness.SetMaintenance(false);
                await harness.StopAsync(testToken);
            }
        }

        /// <summary>
        /// The readiness look-up fails with a thrown <see cref="MyAdminConnectionException"/> (a session expiry whose re-login
        /// MyAdmin rejects) after the service counted as paused. Nothing is written for a thrown failure, so it is passed on at
        /// once, during maintenance, without a hold; the row is not updated.
        /// </summary>
        [Theory(Timeout = 180000)]
        [MemberData(nameof(Providers))]
        public async Task Readiness_AThrownFailureDuringMaintenance_IsPassedOnAtOnce_AndNothingIsWritten(string provider)
        {
            var testToken = TestContext.Current.CancellationToken;
            var connectionString = DigConnectionStringOrSkip(provider);
            // MyAdmin fails the re-login a session expiry starts, so the helper retries the login, with no write, until the
            // test makes MyAdmin reject it.
            using var standIn = new MyAdminStandIn { DeviceDatabaseNames = MyAdminStandIn.Behaviour.SessionExpired, LaterAuth = MyAdminStandIn.Behaviour.Fail };
            await using var harness = await Harness.CreateAsync(nameof(DeviceDIGReadinessService), provider, connectionString, standIn, testToken);
            harness.RecordingStateMachine.OnHandleException = _ => harness.SignalStop();
            var lastChangedBefore = await harness.GetRecordLastChangedUtcAsync();

            harness.Start();
            try
            {
                Assert.True(await BecomesTrueWithinAsync(() => standIn.AuthCount >= 2, InRetriesTimeout, testToken), "The service's call did not reach the re-login.");
                harness.SetMaintenance(true);
                Assert.True(await BecomesTrueWithinAsync(harness.IsCountedAsPaused, PausedTimeout, testToken), "The service did not count as paused during its call.");

                standIn.LaterAuth = MyAdminStandIn.Behaviour.RejectLogin;
                Assert.True(await BecomesTrueWithinAsync(() => !harness.RecordingStateMachine.HandledExceptions.IsEmpty, NextLoginTimeout, testToken),
                    "The failure was not passed on during maintenance.");
                Assert.IsAssignableFrom<MyAdminConnectionException>(harness.RecordingStateMachine.HandledExceptions.First());
                Assert.True(harness.StateMachine.IsStateReasonActive(DIGStateReason.AdapterDatabaseMaintenance));

                await harness.WaitForEndAsync(testToken);
                Assert.Equal(lastChangedBefore, await harness.GetRecordLastChangedUtcAsync());
                Assert.False(harness.IsMarkedPaused(), "The mark stayed after the call failed.");
            }
            finally
            {
                harness.SetMaintenance(false);
                await harness.StopAsync(testToken);
            }
        }

        /// <summary>
        /// F2: maintenance starts while the provisioning call waits to retry MyAdmin's rate limiting (HTTP 429). The next
        /// attempt's mark waits at the write gate, so no request reaches MyAdmin and no mark is written until maintenance ends;
        /// then the request is sent, succeeds and is recorded.
        /// </summary>
        [Theory(Timeout = 120000)]
        [MemberData(nameof(Providers))]
        public async Task Provisioning_MaintenanceDuringRetries_NoRequestOrMarkUntilItEnds_ThenTheDeviceIsRecorded(string provider)
        {
            var testToken = TestContext.Current.CancellationToken;
            var connectionString = DigConnectionStringOrSkip(provider);
            using var standIn = new MyAdminStandIn { Data = MyAdminStandIn.Behaviour.Status, StatusCode = 429, StatusBody = MyAdminStandIn.RateLimitBody };
            await using var harness = await Harness.CreateAsync(nameof(DeviceProvisioningService), provider, connectionString, standIn, testToken);

            harness.Start();
            try
            {
                // The first attempt was answered with HTTP 429, and its mark cleared: the call waits 5 seconds to retry.
                Assert.True(await BecomesTrueWithinAsync(async () => standIn.DataCount >= 1 && (await harness.GetQueueRowAsync(harness.ThirdPartyIds[0]))?.ProvisioningRequestSentUtc == null, InRetriesTimeout, testToken),
                    "The service's first attempt was not answered and its mark cleared.");
                harness.SetMaintenance(true);
                Assert.True(await BecomesTrueWithinAsync(harness.IsCountedAsPaused, PausedTimeout, testToken), "The service did not count as paused during its call.");
                var requests = standIn.DataCount;

                // Longer than the call's next two retry waits.
                await Task.Delay(TimeSpan.FromSeconds(12), testToken);
                Assert.Equal(requests, standIn.DataCount);
                Assert.Null((await harness.GetQueueRowAsync(harness.ThirdPartyIds[0])).ProvisioningRequestSentUtc);
                Assert.True(harness.IsCountedAsPaused(), "The service stopped counting as paused while its mark waited for maintenance.");

                standIn.Data = MyAdminStandIn.Behaviour.Succeed;
                harness.SetMaintenance(false);
                Assert.True(await BecomesTrueWithinAsync(async () => await harness.CountProvisionedAsync() == 1 && await harness.GetQueueRowAsync(harness.ThirdPartyIds[0]) == null, AfterMaintenanceTimeout, testToken),
                    "The device was not provisioned and recorded once maintenance ended.");
                Assert.Equal(requests + 1, standIn.DataCount);
                Assert.Empty(harness.RecordingStateMachine.HandledExceptions);
            }
            finally
            {
                harness.SetMaintenance(false);
                await harness.StopAsync(testToken);
            }
        }

        /// <summary>
        /// F3: MyAdmin's answer comes back during maintenance, after the service counted as paused. Nothing is recorded (the
        /// queue record stays, no provisioned device) until maintenance ends, then the device is recorded; meanwhile the
        /// service has logged the device's serial number at Info.
        /// </summary>
        [Theory(Timeout = 120000)]
        [MemberData(nameof(Providers))]
        public async Task Provisioning_AnAnswerDuringMaintenance_IsRecordedOnlyOnceMaintenanceEnds(string provider)
        {
            var testToken = TestContext.Current.CancellationToken;
            var connectionString = DigConnectionStringOrSkip(provider);
            using var standIn = new MyAdminStandIn { Data = MyAdminStandIn.Behaviour.SucceedWhenReleased };
            await using var harness = await Harness.CreateAsync(nameof(DeviceProvisioningService), provider, connectionString, standIn, testToken);
            using var logCapture = new LogLineCapture(typeof(DeviceProvisioningService));

            harness.Start();
            try
            {
                Assert.True(await BecomesTrueWithinAsync(() => standIn.DataCount >= 1, InRetriesTimeout, testToken), "The service did not call MyAdmin.");
                harness.SetMaintenance(true);
                Assert.True(await BecomesTrueWithinAsync(harness.IsCountedAsPaused, PausedTimeout, testToken), "The service did not count as paused during its call.");

                standIn.LaterAuthGate.SetResult();
                await Task.Delay(HeldWindow, testToken);
                Assert.NotNull(await harness.GetQueueRowAsync(harness.ThirdPartyIds[0]));
                Assert.Equal(0, await harness.CountProvisionedAsync());
                Assert.True(harness.IsCountedAsPaused(), "The service stopped counting as paused during maintenance, once MyAdmin answered.");
                Assert.Contains(logCapture.Lines, line => line.StartsWith("INFO|", StringComparison.Ordinal) && line.Contains(harness.ThirdPartyIds[0], StringComparison.Ordinal)
                    && line.Contains(MyAdminStandIn.ProvisionedSerialNumber, StringComparison.Ordinal) && line.Contains("It is recorded once maintenance ends.", StringComparison.Ordinal));

                harness.SetMaintenance(false);
                Assert.True(await BecomesTrueWithinAsync(async () => await harness.CountProvisionedAsync() == 1 && await harness.GetQueueRowAsync(harness.ThirdPartyIds[0]) == null, AfterMaintenanceTimeout, testToken),
                    "The device was not recorded once maintenance ended.");
                Assert.Equal(1, standIn.DataCount);
            }
            finally
            {
                harness.SetMaintenance(false);
                await harness.StopAsync(testToken);
            }
        }

        /// <summary>
        /// F5: a stop while the service is held for maintenance after MyAdmin provisioned the device. The device is recorded
        /// within the stop's grace period all the same, during maintenance: otherwise a device MyAdmin provisioned would go
        /// unrecorded.
        /// </summary>
        [Theory(Timeout = 120000)]
        [MemberData(nameof(Providers))]
        public async Task Provisioning_AStopWhileHeldAfterASuccess_StillRecordsTheDevice(string provider)
        {
            var testToken = TestContext.Current.CancellationToken;
            var connectionString = DigConnectionStringOrSkip(provider);
            using var standIn = new MyAdminStandIn { Data = MyAdminStandIn.Behaviour.SucceedWhenReleased };
            await using var harness = await Harness.CreateAsync(nameof(DeviceProvisioningService), provider, connectionString, standIn, testToken);

            harness.Start();
            try
            {
                Assert.True(await BecomesTrueWithinAsync(() => standIn.DataCount >= 1, InRetriesTimeout, testToken), "The service did not call MyAdmin.");
                harness.SetMaintenance(true);
                Assert.True(await BecomesTrueWithinAsync(harness.IsCountedAsPaused, PausedTimeout, testToken), "The service did not count as paused during its call.");
                standIn.LaterAuthGate.SetResult();
                await Task.Delay(HeldWindow, testToken);
                Assert.Equal(0, await harness.CountProvisionedAsync());

                harness.SignalStop();
                await harness.WaitForEndAsync(testToken);

                Assert.Equal(1, await harness.CountProvisionedAsync());
                Assert.Null(await harness.GetQueueRowAsync(harness.ThirdPartyIds[0]));
                Assert.Equal(1, standIn.DataCount);
            }
            finally
            {
                harness.SetMaintenance(false);
                await harness.StopAsync(testToken);
            }
        }

        /// <summary>
        /// F6: MyAdmin rejects an attempt before processing it (HTTP 429, answered late, so that the service counted as paused
        /// during the attempt) during maintenance. The clearing of the attempt's mark waits at the write gate until
        /// maintenance ends; then the mark is cleared, and the retry is sent and recorded.
        /// </summary>
        [Theory(Timeout = 120000)]
        [MemberData(nameof(Providers))]
        public async Task Provisioning_ARejectionDuringMaintenance_ClearsTheMarkOnlyOnceMaintenanceEnds(string provider)
        {
            var testToken = TestContext.Current.CancellationToken;
            var connectionString = DigConnectionStringOrSkip(provider);
            var answerDelay = TimeSpan.FromSeconds(5);
            using var standIn = new MyAdminStandIn { Data = MyAdminStandIn.Behaviour.StatusAfterDelay, StatusCode = 429, StatusBody = MyAdminStandIn.RateLimitBody, Delay = answerDelay };
            await using var harness = await Harness.CreateAsync(nameof(DeviceProvisioningService), provider, connectionString, standIn, testToken);

            harness.Start();
            try
            {
                await HeldRejectionDuringMaintenanceAsync(harness, standIn, answerDelay, testToken);

                harness.SetMaintenance(false);
                // The retry comes 5 seconds after the clear, so the cleared mark is there to see before the retry marks it again.
                Assert.True(await BecomesTrueWithinAsync(async () => (await harness.GetQueueRowAsync(harness.ThirdPartyIds[0]))?.ProvisioningRequestSentUtc == null, AfterMaintenanceTimeout, testToken),
                    "The mark was not cleared once maintenance ended.");
                Assert.True(await BecomesTrueWithinAsync(async () => await harness.CountProvisionedAsync() == 1, AfterMaintenanceTimeout, testToken),
                    "The retry was not provisioned and recorded once maintenance ended.");
                Assert.Equal(2, standIn.DataCount);
            }
            finally
            {
                harness.SetMaintenance(false);
                await harness.StopAsync(testToken);
            }
        }

        /// <summary>
        /// F6, at a stop: as above, but the adapter stops while the clearing of the mark waits for maintenance. The mark is
        /// cleared all the same, during maintenance, within the stop's grace period: otherwise the record would move to the
        /// fail table once the mark is stale, for a request MyAdmin never processed. The record stays claimed, as at any stop.
        /// </summary>
        [Theory(Timeout = 120000)]
        [MemberData(nameof(Providers))]
        public async Task Provisioning_ARejectionDuringMaintenance_AtAStop_ClearsTheMarkAnyway(string provider)
        {
            var testToken = TestContext.Current.CancellationToken;
            var connectionString = DigConnectionStringOrSkip(provider);
            var answerDelay = TimeSpan.FromSeconds(5);
            using var standIn = new MyAdminStandIn { Data = MyAdminStandIn.Behaviour.StatusAfterDelay, StatusCode = 429, StatusBody = MyAdminStandIn.RateLimitBody, Delay = answerDelay };
            await using var harness = await Harness.CreateAsync(nameof(DeviceProvisioningService), provider, connectionString, standIn, testToken);

            harness.Start();
            try
            {
                await HeldRejectionDuringMaintenanceAsync(harness, standIn, answerDelay, testToken);

                harness.SignalStop();
                await harness.WaitForEndAsync(testToken);

                var row = await harness.GetQueueRowAsync(harness.ThirdPartyIds[0]);
                Assert.NotNull(row);
                Assert.Null(row.ProvisioningRequestSentUtc);
                Assert.Equal(1, row.ProcessingStatus);
                Assert.Equal(0, await harness.CountProvisionedAsync());
                Assert.Equal(1, standIn.DataCount);
            }
            finally
            {
                harness.SetMaintenance(false);
                await harness.StopAsync(testToken);
            }
        }

        /// <summary>
        /// The first part of both F6 tests: the attempt is marked and sent, maintenance starts while MyAdmin holds it, the
        /// service counts as paused, and MyAdmin's late HTTP 429 leaves the mark in place while maintenance goes on. The next
        /// attempt, should one be sent, succeeds.
        /// </summary>
        static async Task HeldRejectionDuringMaintenanceAsync(Harness harness, MyAdminStandIn standIn, TimeSpan answerDelay, CancellationToken testToken)
        {
            Assert.True(await BecomesTrueWithinAsync(() => standIn.DataCount >= 1, InRetriesTimeout, testToken), "The service did not call MyAdmin.");
            Assert.NotNull((await harness.GetQueueRowAsync(harness.ThirdPartyIds[0])).ProvisioningRequestSentUtc);
            harness.SetMaintenance(true);
            Assert.True(await BecomesTrueWithinAsync(harness.IsCountedAsPaused, PausedTimeout, testToken), "The service did not count as paused during its call.");
            standIn.Data = MyAdminStandIn.Behaviour.Succeed;

            // Past MyAdmin's late answer.
            await Task.Delay(answerDelay + HeldWindow, testToken);
            Assert.NotNull((await harness.GetQueueRowAsync(harness.ThirdPartyIds[0])).ProvisioningRequestSentUtc);
            Assert.Equal(1, standIn.DataCount);
            Assert.True(harness.IsCountedAsPaused(), "The service stopped counting as paused while the clearing of its mark waited for maintenance.");
        }

        /// <summary>
        /// F4: a batch of quick provisionings, none long enough for its call to count as paused (the awaiter's first check is
        /// set to 30 seconds), and maintenance starts mid-batch. The service counts as paused within a few seconds, at its
        /// check before the next device, and sends no request until maintenance ends; then it finishes the batch.
        /// </summary>
        [Theory(Timeout = 180000)]
        [MemberData(nameof(Providers))]
        public async Task Provisioning_MaintenanceMidBatch_PausesBetweenDevices_ThenFinishesTheBatch(string provider)
        {
            const int deviceCount = 20;
            var testToken = TestContext.Current.CancellationToken;
            var connectionString = DigConnectionStringOrSkip(provider);
            using var standIn = new MyAdminStandIn { Data = MyAdminStandIn.Behaviour.SucceedAfterDelay, Delay = TimeSpan.FromMilliseconds(200) };
            await using var harness = await Harness.CreateAsync(nameof(DeviceProvisioningService), provider, connectionString, standIn, testToken, deviceCount, maintenanceCheckInterval: TimeSpan.FromSeconds(30));

            harness.Start();
            try
            {
                Assert.True(await BecomesTrueWithinAsync(() => standIn.DataCount >= 3, InRetriesTimeout, testToken), "The service did not start provisioning the batch.");
                harness.SetMaintenance(true);
                Assert.True(await BecomesTrueWithinAsync(harness.IsCountedAsPaused, PausedTimeout, testToken), "The service did not count as paused mid-batch.");
                var requests = standIn.DataCount;
                var provisioned = await harness.CountProvisionedAsync();
                Assert.True(requests < deviceCount, "The batch was finished before maintenance started.");

                // Longer than the maintenance wait's 5-second check interval.
                await Task.Delay(TimeSpan.FromSeconds(8), testToken);
                Assert.Equal(requests, standIn.DataCount);
                Assert.Equal(provisioned, await harness.CountProvisionedAsync());
                Assert.True(harness.IsCountedAsPaused(), "The service stopped counting as paused during maintenance.");

                harness.SetMaintenance(false);
                Assert.True(await BecomesTrueWithinAsync(async () => await harness.CountProvisionedAsync() == deviceCount, EndTimeout, testToken),
                    "The batch was not finished once maintenance ended.");
                Assert.Equal(deviceCount, standIn.DataCount);
                Assert.Empty(harness.RecordingStateMachine.HandledExceptions);
            }
            finally
            {
                harness.SetMaintenance(false);
                await harness.StopAsync(testToken);
            }
        }

        /// <summary>
        /// F7: the provisioning call fails with a <see cref="MyAdminConnectionException"/> (a session expiry whose re-login
        /// MyAdmin rejects) after the service counted as paused. Handling that failure releases the claim, a write, so the
        /// service is held until maintenance ends: the record stays claimed during maintenance, and is released after.
        /// </summary>
        [Theory(Timeout = 180000)]
        [MemberData(nameof(Providers))]
        public async Task Provisioning_AThrownFailureDuringMaintenance_ReleasesTheClaimOnlyOnceMaintenanceEnds(string provider)
        {
            var testToken = TestContext.Current.CancellationToken;
            var connectionString = DigConnectionStringOrSkip(provider);
            using var standIn = new MyAdminStandIn { Data = MyAdminStandIn.Behaviour.SessionExpired, LaterAuth = MyAdminStandIn.Behaviour.Fail };
            await using var harness = await Harness.CreateAsync(nameof(DeviceProvisioningService), provider, connectionString, standIn, testToken);
            // Stopped once the failure reaches the state machine, so that no next iteration claims the record again.
            harness.RecordingStateMachine.OnHandleException = _ => harness.SignalStop();

            harness.Start();
            try
            {
                await FailedCallHeldDuringMaintenanceAsync(harness, standIn, testToken);

                harness.SetMaintenance(false);
                Assert.True(await BecomesTrueWithinAsync(() => !harness.RecordingStateMachine.HandledExceptions.IsEmpty, AfterMaintenanceTimeout, testToken),
                    "The failure was not passed on once maintenance ended.");
                Assert.IsAssignableFrom<MyAdminConnectionException>(harness.RecordingStateMachine.HandledExceptions.First());
                await harness.WaitForEndAsync(testToken);

                var row = await harness.GetQueueRowAsync(harness.ThirdPartyIds[0]);
                Assert.NotNull(row);
                Assert.Equal(0, row.ProcessingStatus);
                Assert.Null(row.ProvisioningRequestSentUtc);
            }
            finally
            {
                harness.SetMaintenance(false);
                await harness.StopAsync(testToken);
            }
        }

        /// <summary>
        /// As F7, but the adapter stops while the service is held after the failure. The stop ends the hold as a cancellation,
        /// which replaces the failure: nothing is released, and the record stays claimed until its claim goes stale, as at any
        /// stop.
        /// </summary>
        [Theory(Timeout = 180000)]
        [MemberData(nameof(Providers))]
        public async Task Provisioning_AStopWhileHeldAfterAFailure_EndsCancelled_WithTheRecordStillClaimed(string provider)
        {
            var testToken = TestContext.Current.CancellationToken;
            var connectionString = DigConnectionStringOrSkip(provider);
            using var standIn = new MyAdminStandIn { Data = MyAdminStandIn.Behaviour.SessionExpired, LaterAuth = MyAdminStandIn.Behaviour.Fail };
            await using var harness = await Harness.CreateAsync(nameof(DeviceProvisioningService), provider, connectionString, standIn, testToken);

            harness.Start();
            try
            {
                await FailedCallHeldDuringMaintenanceAsync(harness, standIn, testToken);

                harness.SignalStop();
                await harness.WaitForEndAsync(testToken);

                Assert.Empty(harness.RecordingStateMachine.HandledExceptions);
                var row = await harness.GetQueueRowAsync(harness.ThirdPartyIds[0]);
                Assert.NotNull(row);
                Assert.Equal(1, row.ProcessingStatus);
            }
            finally
            {
                harness.SetMaintenance(false);
                await harness.StopAsync(testToken);
            }
        }

        /// <summary>
        /// The first part of both tests of a failed call: MyAdmin answers the attempt that the session has expired (its mark
        /// is cleared at once, before maintenance), the helper's re-login fails and is retried, maintenance starts and the
        /// service counts as paused, then MyAdmin rejects the next login, which ends the call with a failure. The service is
        /// held: the record stays claimed and the failure doesn't reach the state machine.
        /// </summary>
        static async Task FailedCallHeldDuringMaintenanceAsync(Harness harness, MyAdminStandIn standIn, CancellationToken testToken)
        {
            Assert.True(await BecomesTrueWithinAsync(async () => standIn.AuthCount >= 2 && (await harness.GetQueueRowAsync(harness.ThirdPartyIds[0]))?.ProvisioningRequestSentUtc == null, InRetriesTimeout, testToken),
                "The service's call did not reach the re-login with its mark cleared.");
            harness.SetMaintenance(true);
            Assert.True(await BecomesTrueWithinAsync(harness.IsCountedAsPaused, PausedTimeout, testToken), "The service did not count as paused during its call.");

            var loginsBeforeTheRejection = standIn.AuthCount;
            standIn.LaterAuth = MyAdminStandIn.Behaviour.RejectLogin;
            Assert.True(await BecomesTrueWithinAsync(() => standIn.AuthCount > loginsBeforeTheRejection, NextLoginTimeout, testToken), "The helper did not log in again.");
            await Task.Delay(HeldWindow, testToken);

            Assert.Empty(harness.RecordingStateMachine.HandledExceptions);
            Assert.Equal(1, (await harness.GetQueueRowAsync(harness.ThirdPartyIds[0])).ProcessingStatus);
            Assert.True(harness.IsCountedAsPaused(), "The service stopped counting as paused during maintenance, after its call failed.");
            Assert.Equal(1, standIn.DataCount);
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
        /// A prerequisite checker with nothing to wait for: neither service has prerequisites.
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
        /// A provisioning queue record's claim and mark, as the database holds them.
        /// </summary>
        sealed class QueueRow
        {
            public int ProcessingStatus { get; set; }
            public DateTime? ProvisioningRequestSentUtc { get; set; }
        }

        /// <summary>
        /// One service under test, with its rows in the database, the real awaiter and state machine, and the real MyAdmin
        /// helper logged in to the stand-in.
        /// </summary>
        sealed class Harness : IAsyncDisposable
        {
            readonly string provider;
            readonly string connectionString;
            readonly BackgroundService service;
            readonly AdapterStopTokens stopTokens;
            readonly CancellationTokenSource hostStoppingTokenSource = new();
            Task run;

            Harness(string provider, string connectionString, string serviceName, IReadOnlyList<string> thirdPartyIds, DIGStateMachine stateMachine, RecordingStateMachine recordingStateMachine, BackgroundService service, AdapterStopTokens stopTokens)
            {
                this.provider = provider;
                this.connectionString = connectionString;
                ServiceName = serviceName;
                ThirdPartyIds = thirdPartyIds;
                StateMachine = stateMachine;
                RecordingStateMachine = recordingStateMachine;
                this.service = service;
                this.stopTokens = stopTokens;
            }

            public string ServiceName { get; }

            /// <summary>The ThirdPartyIds of the test's rows, in the order the service takes them.</summary>
            public IReadOnlyList<string> ThirdPartyIds { get; }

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

            /// <param name="deviceCount">For the provisioning service, how many queue records to add.</param>
            /// <param name="maintenanceCheckInterval">The awaiter's <c>PausableWaitMaintenanceCheckInterval</c>, if not its default.</param>
            public static async Task<Harness> CreateAsync(string serviceName, string provider, string connectionString, MyAdminStandIn standIn, CancellationToken cancellationToken, int deviceCount = 1, TimeSpan? maintenanceCheckInterval = null)
            {
                var runId = Guid.NewGuid().ToString("N")[..12];
                var thirdPartyIds = Enumerable.Range(1, deviceCount).Select(device => deviceCount == 1 ? $"pausetest-{runId}" : $"pausetest-{runId}-{device:D3}").ToList();
                await SeedAsync(serviceName, provider, connectionString, thirdPartyIds);

                var stateMachine = new DIGStateMachine(Mock.Of<IDIGAdapterConfiguration>(), [new ServiceOptions { ServiceName = serviceName, PauseForDatabaseMaintenance = true }]);
                stateMachine.SetStateReason(DIGStateReason.ApplicationNotInitialized, false);
                stateMachine.RegisterService(serviceName, true);
                var recordingStateMachine = new RecordingStateMachine(stateMachine);

                var helper = new MyAdminAPIHelper(new MyAdminExceptionHelper());
                await helper.AuthenticateMyAdminAPIAsync(standIn.Endpoint, "user", "password", cancellationToken: cancellationToken);

                var configuration = new Mock<IDIGAdapterConfiguration>();
                configuration.Setup(adapterConfiguration => adapterConfiguration.TimeoutSecondsForDIGTasks).Returns(30);
                configuration.Setup(adapterConfiguration => adapterConfiguration.DeviceProvisioningServiceMaxClaimAttempts).Returns(5);
                var serviceTracker = new Mock<DIGServiceTracker>();
                serviceTracker
                    .Setup(tracker => tracker.UpdateDbOServiceTrackingRecordAsync(It.IsAny<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>(), It.IsAny<DIGAdapterService>(),
                        It.IsAny<DateTime?>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()))
                    .Returns(Task.CompletedTask);

                var stopTokens = new AdapterStopTokens();
                BackgroundService service;
                if (serviceName == nameof(DeviceDIGReadinessService))
                {
                    var awaiter = new global::GeotabDIGAdapter.BackgroundServiceAwaiter<DeviceDIGReadinessService>(new NoPrerequisites(), recordingStateMachine);
                    if (maintenanceCheckInterval.HasValue)
                    {
                        awaiter.PausableWaitMaintenanceCheckInterval = maintenanceCheckInterval.Value;
                    }
                    service = new DeviceDIGReadinessService(configuration.Object, stopTokens, new DIGAdapterDatabaseObjectNames(), Mock.Of<DIGAdapterEnvironment>(),
                        awaiter, new ExceptionHelper(), helper, serviceTracker.Object, recordingStateMachine,
                        CreateContext(provider, connectionString), new GenericEntityPersister<DbGdaProvisionedDevice>(new EntityPersistenceLogger()));
                }
                else
                {
                    var awaiter = new global::GeotabDIGAdapter.BackgroundServiceAwaiter<DeviceProvisioningService>(new NoPrerequisites(), recordingStateMachine);
                    if (maintenanceCheckInterval.HasValue)
                    {
                        awaiter.PausableWaitMaintenanceCheckInterval = maintenanceCheckInterval.Value;
                    }
                    service = new DeviceProvisioningService(configuration.Object, stopTokens, new DIGAdapterDatabaseObjectNames(), Mock.Of<DIGAdapterEnvironment>(),
                        awaiter, new ExceptionHelper(), helper, serviceTracker.Object, recordingStateMachine,
                        CreateContext(provider, connectionString),
                        new GenericEntityPersister<DbGdaQProvisionDevice>(new EntityPersistenceLogger()),
                        new GenericEntityPersister<DbGdaQProvisionDeviceFail>(new EntityPersistenceLogger()),
                        new GenericEntityPersister<DbGdaProvisionedDevice>(new EntityPersistenceLogger()),
                        new DbGdaQProvisionDeviceDbGdaProvisionedDeviceEntityMapper(),
                        new DbGdaQProvisionDeviceDbGdaQProvisionDeviceFailEntityMapper());
                }
                return new Harness(provider, connectionString, serviceName, thirdPartyIds, stateMachine, recordingStateMachine, service, stopTokens);
            }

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
            /// The queue record's claim and mark, or null once it has left the queue.
            /// </summary>
            public async Task<QueueRow> GetQueueRowAsync(string thirdPartyId)
            {
                using var connection = OpenConnection(provider, connectionString);
                return await connection.QuerySingleOrDefaultAsync<QueueRow>(Sql(provider,
                    @"SELECT CAST(""ProcessingStatus"" AS integer) AS ""ProcessingStatus"", ""ProvisioningRequestSentUtc"" FROM gda.""Q_ProvisionDevices"" WHERE ""ThirdPartyId"" = @ThirdPartyId;",
                    "SELECT CAST(ProcessingStatus AS int) AS ProcessingStatus, ProvisioningRequestSentUtc FROM [gda].[Q_ProvisionDevices] WHERE ThirdPartyId = @ThirdPartyId;"),
                    new { ThirdPartyId = thirdPartyId });
            }

            /// <summary>
            /// How many of the test's devices are recorded as provisioned.
            /// </summary>
            public async Task<int> CountProvisionedAsync()
            {
                using var connection = OpenConnection(provider, connectionString);
                return await connection.ExecuteScalarAsync<int>(Sql(provider,
                    @"SELECT COUNT(*) FROM gda.""ProvisionedDevices"" WHERE ""ThirdPartyId"" = ANY(@ThirdPartyIds);",
                    "SELECT COUNT(*) FROM [gda].[ProvisionedDevices] WHERE ThirdPartyId IN @ThirdPartyIds;"),
                    new { ThirdPartyIds = ThirdPartyIds.ToArray() });
            }

            /// <summary>
            /// The readiness test's provisioned device's <c>RecordLastChangedUtc</c>, which processing a look-up's result updates.
            /// </summary>
            public async Task<DateTime> GetRecordLastChangedUtcAsync()
            {
                using var connection = OpenConnection(provider, connectionString);
                return await connection.ExecuteScalarAsync<DateTime>(Sql(provider,
                    @"SELECT ""RecordLastChangedUtc"" FROM gda.""ProvisionedDevices"" WHERE ""ThirdPartyId"" = @ThirdPartyId;",
                    "SELECT RecordLastChangedUtc FROM [gda].[ProvisionedDevices] WHERE ThirdPartyId = @ThirdPartyId;"),
                    new { ThirdPartyId = ThirdPartyIds[0] });
            }

            static async Task SeedAsync(string serviceName, string provider, string connectionString, IReadOnlyList<string> thirdPartyIds)
            {
                using var connection = OpenConnection(provider, connectionString);
                var createdUtc = DateTime.SpecifyKind(DateTime.UtcNow.AddMinutes(-1), DateTimeKind.Unspecified);
                if (serviceName == nameof(DeviceDIGReadinessService))
                {
                    var pending = await connection.ExecuteScalarAsync<long>(Sql(provider,
                        @"SELECT COUNT(*) FROM gda.""ProvisionedDevices"" WHERE ""IsOkayToSendDataToGeotab"" = false;",
                        "SELECT COUNT(*) FROM [gda].[ProvisionedDevices] WHERE IsOkayToSendDataToGeotab = 0;"));
                    Assert.True(pending == 0, $"The provisioned devices table holds {pending} device(s) not yet DIG-ready, which the service would check too. Point the tests at a scratch database.");
                    foreach (var thirdPartyId in thirdPartyIds)
                    {
                        await connection.ExecuteAsync(Sql(provider,
                            @"INSERT INTO gda.""ProvisionedDevices"" (""ThirdPartyId"", ""GeotabSerialNumber"", ""IsOkayToSendDataToGeotab"", ""RecordLastChangedUtc"") VALUES (@ThirdPartyId, @SerialNumber, false, @CreatedUtc);",
                            "INSERT INTO [gda].[ProvisionedDevices] (ThirdPartyId, GeotabSerialNumber, IsOkayToSendDataToGeotab, RecordLastChangedUtc) VALUES (@ThirdPartyId, @SerialNumber, 0, @CreatedUtc);"),
                            new { ThirdPartyId = thirdPartyId, SerialNumber = "G9P" + thirdPartyId[^9..].ToUpperInvariant(), CreatedUtc = createdUtc });
                    }
                }
                else
                {
                    var queued = await connection.ExecuteScalarAsync<long>(Sql(provider,
                        @"SELECT COUNT(*) FROM gda.""Q_ProvisionDevices"";",
                        "SELECT COUNT(*) FROM [gda].[Q_ProvisionDevices];"));
                    Assert.True(queued == 0, $"The provisioning queue holds {queued} record(s), which the service would claim too. Point the tests at a scratch database.");
                    // A second apart in creation time, so that the service claims them in order.
                    foreach (var thirdPartyId in thirdPartyIds)
                    {
                        await connection.ExecuteAsync(Sql(provider,
                            @"INSERT INTO gda.""Q_ProvisionDevices"" (""ThirdPartyId"", ""ProductId"", ""RecordCreationTimeUtc"", ""RecordLastChangedUtc"") VALUES (@ThirdPartyId, 1, @CreatedUtc, @CreatedUtc);",
                            "INSERT INTO [gda].[Q_ProvisionDevices] (ThirdPartyId, ProductId, RecordCreationTimeUtc, RecordLastChangedUtc) VALUES (@ThirdPartyId, 1, @CreatedUtc, @CreatedUtc);"),
                            new { ThirdPartyId = thirdPartyId, CreatedUtc = createdUtc });
                        createdUtc = createdUtc.AddSeconds(1);
                    }
                }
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
                    foreach (var (postgreSqlTable, sqlServerTable) in new[]
                    {
                        (@"gda.""Q_ProvisionDevices""", "[gda].[Q_ProvisionDevices]"),
                        (@"gda.""Q_ProvisionDevicesFail""", "[gda].[Q_ProvisionDevicesFail]"),
                        (@"gda.""ProvisionedDevices""", "[gda].[ProvisionedDevices]"),
                    })
                    {
                        await connection.ExecuteAsync(Sql(provider,
                            $@"DELETE FROM {postgreSqlTable} WHERE ""ThirdPartyId"" = ANY(@ThirdPartyIds);",
                            $"DELETE FROM {sqlServerTable} WHERE ThirdPartyId IN @ThirdPartyIds;"),
                            new { ThirdPartyIds = ThirdPartyIds.ToArray() });
                    }
                }
                stopTokens.Dispose();
                hostStoppingTokenSource.Dispose();
            }
        }
    }
}
