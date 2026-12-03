using Dapper;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Coordination;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Services;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Tests.AdapterTablesDatabaseSupport;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// A publisher beside the convergence world's adapter, for the adapter's database maintenance service: it holds the
    /// scratch database's lease, and its maintenance coordinator runs on the real clock over a read gate of its own, as a
    /// publisher's does, or on a test's clock, ticked by the test. The service's waits are shortened through its test seams. The scene captures what the service
    /// and its pause log, and reads the request and lease rows while the service runs. Disposed, it stops the coordinator,
    /// puts the lease and request rows back as the cumulative script seeds them, and deletes the maintenance log rows the
    /// service wrote; the partitions a run adds stay, as they are the adapter's own, for dates it reaches anyway.
    /// </summary>
    sealed class MaintenanceScene : IAsyncDisposable
    {
        /// <summary>
        /// The publisher's machine, under the prefix the coordinator tests take for a test's own.
        /// </summary>
        public const string PublisherMachine = "GCAP-TEST-PUBLISHER-MAINTENANCE";

        /// <summary>
        /// The error the trigger <see cref="FailTheRequestWritesAsync"/> installs raises.
        /// </summary>
        public const string FailedWriteMessage = "gcap test: the maintenance request write fails";

        const string FailingTrigger = "gcapTestFailRequestWrite";

        readonly ConvergenceWorld world;
        readonly LogLineCapture capture = new(typeof(DatabaseMaintenanceService2), typeof(GcapMaintenancePause));
        PublisherLeaseStore leaseStore;
        Guid leaseId;
        long lastLogIdBefore;
        DbConnection watcher;
        ObservableTimeProvider clock;
        GcapMaintenanceRequestStore requests;

        MaintenanceScene(ConvergenceWorld world)
        {
            this.world = world;
        }

        MaintenanceCoordinator Coordinator { get; set; }

        /// <summary>The publisher's read gate, which its coordinator closes while a request is in place.</summary>
        public ReadGate Gate { get; private set; }

        /// <summary>The world's maintenance service, held at the top of its loop between steps.</summary>
        public DatabaseMaintenanceService2 Maintenance => world.Adapter.Service<DatabaseMaintenanceService2>().Service;

        /// <summary>The lines the service and its pause logged so far, each as LEVEL|message.</summary>
        public IReadOnlyList<string> LogLines => capture.Lines;

        string Provider => world.Provider;

        static CancellationToken Token => TestContext.Current.CancellationToken;

        string Q(string name) => Quote(Provider, name);

        string Gcap(string table) => Provider == "SQLServer" ? $"[gcap].[{table}]" : $"gcap.\"{table}\"";

        /// <summary>
        /// The scene on <paramref name="world"/>'s scratch database, whose lease and request rows must be as seeded. With
        /// <paramref name="clock"/>, the coordinator runs on it and only when <see cref="TickAfterAsync"/> ticks it.
        /// </summary>
        public static async Task<MaintenanceScene> StartAsync(ConvergenceWorld world, ObservableTimeProvider clock = null)
        {
            var scene = new MaintenanceScene(world) { clock = clock };
            try
            {
                await scene.StartAsync();
                return scene;
            }
            catch
            {
                await scene.DisposeAsync();
                throw;
            }
        }

        async Task StartAsync()
        {
            var inUse = await world.Admin.ExecuteScalarAsync<int>($"SELECT (SELECT COUNT(*) FROM {Gcap("PublisherLease")} WHERE {Q("LeaseId")} IS NOT NULL) + (SELECT COUNT(*) FROM {Gcap("MaintenanceRequest")} WHERE {Q("State")} <> 0 OR {Q("RequestId")} IS NOT NULL);");
            Assert.True(inUse == 0, "The scratch database's lease or maintenance request isn't as seeded: clean it before running the maintenance tests.");
            // An identity reseeded on a table that has never held a row gives its first row the reseed value, 0 on SQL
            // Server: so an empty table's mark is below any id.
            lastLogIdBefore = await world.Admin.ExecuteScalarAsync<long?>($"SELECT MAX({Q("id")}) FROM {TableName(Provider, "DBMaintenanceLogs2")};") ?? long.MinValue;
            await StopFailingTheRequestWritesAsync();
            watcher = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(Provider);

            // On PostgreSQL as the publisher's own role, as the world's publisher reads.
            leaseStore = new PublisherLeaseStore(await GcapDatabaseTestSupport.CreateContextOrSkipAsync(Provider, postgreSqlRole: Provider == "PostgreSQL" ? "geotabpublisher_client" : null, sqlServerUser: Provider == "PostgreSQL" ? null : "geotabpublisher_client"));
            var identity = new PublisherIdentity(Guid.NewGuid(), PublisherMachine, Environment.ProcessId, "5.3.0.0");
            Assert.Equal(LeaseTakeOutcome.Taken, (await leaseStore.TakeAsync(identity, false, Token)).Outcome);
            leaseId = identity.LeaseId;
            requests = new GcapMaintenanceRequestStore(await GcapDatabaseTestSupport.CreateContextOrSkipAsync(Provider));
            var time = clock ?? TimeProvider.System;
            Gate = new ReadGate(time, new PublisherReadConnectionCloser(await GcapDatabaseTestSupport.CreateContextOrSkipAsync(Provider)));
            Coordinator = new MaintenanceCoordinator(leaseStore, leaseId, Gate, new Stopper(), time);
            if (clock == null)
            {
                await Coordinator.StartAsync(Token);
            }
            else
            {
                await Coordinator.TickAsync(Token);
            }
            Assert.True(Gate.IsOpen, "The coordinator's first tick, with no request in place, didn't open the gate.");
        }

        /// <summary>
        /// Moves the test's clock on by <paramref name="elapsed"/> and runs one tick of the coordinator.
        /// </summary>
        public async Task TickAfterAsync(TimeSpan elapsed)
        {
            clock.Advance(elapsed);
            await Coordinator.TickAsync(Token);
        }

        /// <summary>
        /// Puts a request in place as the adapter's maintenance service does, for a Level 2 run on the world's machine: its id.
        /// </summary>
        public Task<Guid> WriteRequestAsync() => requests.WriteRequestAsync(GcapMaintenanceOperation.Level2, AdapterServiceHost.MachineName, Token);

        /// <summary>
        /// Releases the request, as the service's run does at its end.
        /// </summary>
        public Task<bool> ReleaseRequestAsync(Guid requestId) => requests.ReleaseAsync(requestId, Token);

        /// <summary>
        /// Puts the request row back as the cumulative script seeds it: a release leaves its request's id, which the
        /// world's check before a reset expects gone.
        /// </summary>
        public Task PutTheRequestBackAsSeededAsync() => world.Admin.ExecuteAsync(
            $"UPDATE {Gcap("MaintenanceRequest")} SET {Q("RequestId")} = NULL, {Q("Operation")} = NULL, {Q("State")} = 0, {Q("MachineName")} = NULL, {Q("RequestedUtc")} = NULL, {Q("RefreshedUtc")} = NULL WHERE {Q("id")} = 1;");

        /// <summary>
        /// Moves the lease's heartbeat <paramref name="by"/> into the past, as a publisher stopped that long ago left it.
        /// </summary>
        public Task AgeTheHeartbeatAsync(TimeSpan by) => world.Admin.ExecuteAsync(Provider == "SQLServer"
            ? $"UPDATE [gcap].[PublisherLease] SET [HeartbeatUtc] = DATEADD(SECOND, -{(int)by.TotalSeconds}, [HeartbeatUtc]) WHERE [id] = 1;"
            : $"UPDATE gcap.\"PublisherLease\" SET \"HeartbeatUtc\" = \"HeartbeatUtc\" - INTERVAL '{(int)by.TotalSeconds} seconds' WHERE \"id\" = 1;");

        /// <summary>
        /// Shortens the service's waits: for the other services and the publisher, the partition run's cap on the
        /// publisher, and its request's refreshes; it checks every 250 ms.
        /// </summary>
        public void ShortenTheWaits(TimeSpan wait, TimeSpan cap, TimeSpan refresh)
        {
            Maintenance.WaitTimeoutForPausingOtherServices = wait;
            Maintenance.PublisherWaitCapForPartitionRun = cap;
            Maintenance.PauseCheckInterval = TimeSpan.FromMilliseconds(250);
            Maintenance.PublisherRequestRefreshInterval = refresh;
        }

        /// <summary>
        /// Makes the periodic partition run due: its latest success 21 days back, past its 20-day interval.
        /// </summary>
        public void MakeThePeriodicPartitionRunDue()
        {
            var back = DateTime.UtcNow.AddDays(-21);
            SetLatestLog(nameof(DatabaseMaintenanceService2.LatestPartitionDbDBMaintenanceLog2), new DbDBMaintenanceLog2 { MaintenanceTypeId = (short)DBMaintenanceType.Partition.Id, StartTimeUtc = back, EndTimeUtc = back, Success = true, RecordLastChangedUtc = back });
        }

        /// <summary>
        /// Makes Level 2 due, as if it had never run.
        /// </summary>
        public void MakeLevel2Due() => SetLatestLog(nameof(DatabaseMaintenanceService2.LatestLevel2DbDBMaintenanceLog2), null);

        void SetLatestLog(string property, DbDBMaintenanceLog2 log) => typeof(DatabaseMaintenanceService2).GetProperty(property).SetValue(Maintenance, log);

        /// <summary>
        /// The maintenance log rows the service wrote since the scene started, in the order written.
        /// </summary>
        public async Task<IReadOnlyList<DbDBMaintenanceLog2>> NewLogsAsync() =>
            (await world.Admin.QueryAsync<DbDBMaintenanceLog2>($"SELECT * FROM {TableName(Provider, "DBMaintenanceLogs2")} WHERE {Q("id")} > @Before ORDER BY {Q("id")};", new { Before = lastLogIdBefore })).ToList();

        /// <summary>
        /// The maintenance request's row and the lease's acknowledgement as read at one moment of the database's clock,
        /// and whether the gate was open just after.
        /// </summary>
        public sealed class Observation
        {
            public DateTime At { get; set; }
            public Guid? RequestId { get; set; }
            public string Operation { get; set; }
            public short State { get; set; }
            public DateTime? RequestedUtc { get; set; }
            public DateTime? RefreshedUtc { get; set; }
            public Guid? AckRequestId { get; set; }
            public bool GateOpen { get; set; }
        }

        /// <summary>
        /// Reads the request and lease rows now.
        /// </summary>
        public async Task<Observation> ObserveAsync()
        {
            var observation = await watcher.QuerySingleAsync<Observation>(Provider == "SQLServer"
                ? "SELECT SYSUTCDATETIME() AS [At], r.[RequestId], r.[Operation], r.[State], r.[RequestedUtc], r.[RefreshedUtc], l.[AckRequestId] FROM [gcap].[MaintenanceRequest] r CROSS JOIN [gcap].[PublisherLease] l;"
                : "SELECT clock_timestamp() AT TIME ZONE 'UTC' AS \"At\", r.\"RequestId\", r.\"Operation\", r.\"State\", r.\"RequestedUtc\", r.\"RefreshedUtc\", l.\"AckRequestId\" FROM gcap.\"MaintenanceRequest\" r CROSS JOIN gcap.\"PublisherLease\" l;");
            observation.GateOpen = Gate.IsOpen;
            return observation;
        }

        /// <summary>
        /// Runs one iteration of the maintenance service, reading the request and lease rows about every 100 ms meanwhile
        /// and once after; returns what was read and how long the iteration took.
        /// </summary>
        public async Task<(IReadOnlyList<Observation> Seen, TimeSpan Took)> StepWatchingAsync()
        {
            var seen = new List<Observation>();
            var took = Stopwatch.StartNew();
            var step = world.StepAsync<DatabaseMaintenanceService2>();
            while (step.IsCompleted == false)
            {
                seen.Add(await ObserveAsync());
                await Task.WhenAny(step, Task.Delay(100, Token));
            }
            await step;
            took.Stop();
            seen.Add(await ObserveAsync());
            return (seen, took.Elapsed);
        }

        /// <summary>
        /// Makes the adapter's write of a request fail until <see cref="StopFailingTheRequestWritesAsync"/>: a trigger
        /// raises <see cref="FailedWriteMessage"/> when the request row goes from released to requested, as a refused
        /// statement would. Its refreshes and releases still go through.
        /// </summary>
        public async Task FailTheRequestWritesAsync()
        {
            await StopFailingTheRequestWritesAsync();
            if (Provider == "SQLServer")
            {
                await world.Admin.ExecuteAsync($"CREATE TRIGGER [gcap].[{FailingTrigger}] ON [gcap].[MaintenanceRequest] AFTER UPDATE AS BEGIN SET NOCOUNT ON; " +
                    $"IF EXISTS (SELECT 1 FROM inserted i JOIN deleted d ON d.[id] = i.[id] WHERE i.[State] = 1 AND d.[State] = 0) THROW 50000, N'{FailedWriteMessage}', 1; END");
                return;
            }
            await world.Admin.ExecuteAsync($"CREATE FUNCTION gcap.\"{FailingTrigger}\"() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN " +
                $"IF NEW.\"State\" = 1 AND OLD.\"State\" = 0 THEN RAISE EXCEPTION '{FailedWriteMessage}'; END IF; RETURN NEW; END $$; " +
                $"CREATE TRIGGER \"{FailingTrigger}\" BEFORE UPDATE ON gcap.\"MaintenanceRequest\" FOR EACH ROW EXECUTE FUNCTION gcap.\"{FailingTrigger}\"();");
        }

        /// <summary>
        /// Drops the trigger <see cref="FailTheRequestWritesAsync"/> installs, if it's there.
        /// </summary>
        public Task StopFailingTheRequestWritesAsync() => world.Admin.ExecuteAsync(Provider == "SQLServer"
            ? $"DROP TRIGGER IF EXISTS [gcap].[{FailingTrigger}];"
            : $"DROP TRIGGER IF EXISTS \"{FailingTrigger}\" ON gcap.\"MaintenanceRequest\"; DROP FUNCTION IF EXISTS gcap.\"{FailingTrigger}\"();");

        public async ValueTask DisposeAsync()
        {
            capture.Dispose();
            if (Coordinator != null)
            {
                await Coordinator.DisposeAsync();
            }
            if (watcher != null)
            {
                await watcher.DisposeAsync();
            }
            await StopFailingTheRequestWritesAsync();
            // Both rows as the cumulative script seeds them: a release leaves its request's id, which the world's reset
            // check expects gone.
            await world.Admin.ExecuteAsync(
                $"UPDATE {Gcap("PublisherLease")} SET {Q("LeaseId")} = NULL, {Q("MachineName")} = NULL, {Q("ProcessId")} = NULL, {Q("PublisherVersion")} = NULL, {Q("StartedUtc")} = NULL, " +
                $"{Q("HeartbeatUtc")} = NULL, {Q("AckRequestId")} = NULL, {Q("AckRefreshedUtc")} = NULL, {Q("AckUtc")} = NULL, {Q("AckOverdueUtc")} = NULL WHERE {Q("id")} = 1; " +
                $"UPDATE {Gcap("MaintenanceRequest")} SET {Q("RequestId")} = NULL, {Q("Operation")} = NULL, {Q("State")} = 0, {Q("MachineName")} = NULL, {Q("RequestedUtc")} = NULL, {Q("RefreshedUtc")} = NULL WHERE {Q("id")} = 1; " +
                $"DELETE FROM {TableName(Provider, "DBMaintenanceLogs2")} WHERE {Q("id")} > @Before;", new { Before = lastLogIdBefore });
        }

        // A publisher that never stops: these tests don't lose the lease.
        sealed class Stopper : IPublisherStopper
        {
            public CancellationToken StopToken => CancellationToken.None;
            public int ExitCode => 0;
            public void RefuseStart(string reason, Exception exception = null) => Assert.Fail($"The publisher refused to start: {reason}");
            public void StopAtOnce(string reason, Exception exception = null) => Assert.Fail($"The publisher stopped: {reason}");
        }
    }
}
