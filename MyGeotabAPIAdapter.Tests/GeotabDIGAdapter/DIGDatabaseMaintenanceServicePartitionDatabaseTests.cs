using Dapper;
using Moq;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.EntityPersisters;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Helpers;
using MyGeotabAPIAdapter.Logging;
using NLog;
using NLog.Config;
using NLog.Targets;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Tests.DIGManagePartitionsDatabaseTests;
using static MyGeotabAPIAdapter.Tests.DIGPartitionTestDatabase;
using DigMaintenanceService = GeotabDIGAdapter.Services.DatabaseMaintenanceService;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Runs the Geotab DIG Adapter's <see cref="DigMaintenanceService"/> partition creation and retirement against real
    /// databases, with the adapter's own unit of work context and repositories. On PostgreSQL, with more partitions to create
    /// or to retire than one call of the function handles, the service must call it until it reports that none remain, each
    /// call a transaction of its own, logging each retirement call's report as that call returns; on SQL Server it must make
    /// exactly one call, as before. The service's unit tests check the loop with a stand-in; only a real database shows that
    /// the statement, its one parameter object and the read of the result work.
    /// <para>
    /// Opt-in: set GEOTABDIGADAPTER_TEST_POSTGRESQL_CONNECTIONSTRING and/or GEOTABDIGADAPTER_TEST_SQLSERVER_CONNECTIONSTRING to
    /// the connection string of a scratch database holding the current gda schema; without one, a test is skipped. The login
    /// must own the gda tables, or be a superuser. A test refuses a database the adapter has used, or whose partitioned
    /// tables hold any row. The tests commit: on PostgreSQL a test removes every dated partition and the DigPartitionInfo
    /// row, sets up its own, and puts back what the database had when it ends, each step committing after every
    /// <see cref="DropsPerCleanupTransaction"/> partitions; on SQL Server a test merges away the boundaries it created and
    /// deletes the DigPartitionInfo row it added. Don't point them at a database an adapter is writing to.
    /// </para>
    /// </summary>
    [Collection(nameof(DIGPartitionDatabaseTestCollection))]
    public class DIGDatabaseMaintenanceServicePartitionDatabaseTests
    {
        const string ServiceLoggerName = "GeotabDIGAdapter.Services.DatabaseMaintenanceService";
        const string MSSQLPartitionFunctionName = "DateTimePartitionFunction_GeotabDigAdapter";

        /// <summary>
        /// Captures, until disposed, what the named logger logs at Info and above from the code the creating test runs, as
        /// "level|message". It changes NLog's global configuration, which is why these tests run alone (see
        /// <see cref="DIGPartitionDatabaseTestCollection"/>).
        /// </summary>
        internal sealed class InfoLogCapture : IDisposable
        {
            const string ScopePropertyName = nameof(InfoLogCapture);

            readonly LoggingConfiguration configuration;
            readonly LoggingRule rule;
            readonly MemoryTarget target;
            readonly IDisposable scope;
            readonly string captureId = Guid.NewGuid().ToString("N");

            public InfoLogCapture(string loggerName)
            {
                target = new MemoryTarget($"{nameof(InfoLogCapture)}{captureId}") { Layout = $"${{scopeproperty:item={ScopePropertyName}}}|${{level}}|${{message}}" };
                configuration = LogManager.Configuration ?? new LoggingConfiguration();
                configuration.AddTarget(target);
                rule = new LoggingRule(loggerName, NLog.LogLevel.Info, NLog.LogLevel.Fatal, target);
                configuration.LoggingRules.Insert(0, rule);
                LogManager.Configuration = configuration;
                scope = ScopeContext.PushProperty(ScopePropertyName, captureId);
            }

            public IList<string> Events => target.Logs
                .Where(logEvent => logEvent.StartsWith(captureId + "|", StringComparison.Ordinal))
                .Select(logEvent => logEvent[(captureId.Length + 1)..])
                .ToList();

            public void Dispose()
            {
                scope.Dispose();
                configuration.LoggingRules.Remove(rule);
                configuration.RemoveTarget(target.Name);
                LogManager.Configuration = configuration;
            }
        }

        /// <summary>
        /// The service, with what its partition creation and retirement read: the configured interval and retention, the
        /// database object names and the database context. The pause and the service tracking are not part of these methods.
        /// </summary>
        static DigMaintenanceService CreateService(string provider, string connectionString, string partitionInterval, int failTableRetentionDays)
        {
            var configuration = new Mock<IDIGAdapterConfiguration>();
            configuration.Setup(adapterConfiguration => adapterConfiguration.PartitionInterval).Returns(partitionInterval);
            configuration.Setup(adapterConfiguration => adapterConfiguration.FailTableRetentionDays).Returns(failTableRetentionDays);
            return new DigMaintenanceService(configuration.Object, Mock.Of<IAdapterStopTokens>(), Mock.Of<global::GeotabDIGAdapter.IAdapterEnvironment<DbGdaOServiceTracking>>(),
                null, new DIGAdapterDatabaseObjectNames(), Mock.Of<IExceptionHelper>(), Mock.Of<IGenericEntityPersister<DbGdaDigMaintenanceLog>>(),
                Mock.Of<global::GeotabDIGAdapter.IServiceTracker<DbGdaOServiceTracking>>(), null, Mock.Of<IStringHelper>(), UnitOfWorkPartialCommitDatabaseTests.CreateContext(provider, connectionString));
        }

        static async Task<List<DateTime>> MSSQLBoundariesAsync(DbConnection connection)
        {
            return (await connection.QueryAsync<DateTime>($@"
SELECT CONVERT(datetime2(7), prv.value)
FROM sys.partition_range_values prv
JOIN sys.partition_functions pf ON pf.function_id = prv.function_id
WHERE pf.name = '{MSSQLPartitionFunctionName}'
ORDER BY prv.boundary_id;")).ToList();
        }

        /// <summary>
        /// Calls spManageDigPartitions, each call committed, until it reports that none remain.
        /// </summary>
        internal static async Task CreatePartitionsCommittedAsync(DbConnection connection, DateTime minDateTimeUtc, string partitionInterval)
        {
            for (var call = 0; call < 50; call++)
            {
                if (await connection.ExecuteScalarAsync<bool>(@"SELECT gda.""spManageDigPartitions""(@MinDateTimeUtc::timestamp without time zone, @PartitionInterval::text, 180);",
                    new { MinDateTimeUtc = minDateTimeUtc, PartitionInterval = partitionInterval }, commandTimeout: CommandTimeoutSeconds) == false)
                {
                    return;
                }
            }
            throw new InvalidOperationException("spManageDigPartitions still reported partitions remaining after 50 calls.");
        }

        /// <summary>
        /// Daily, from today, on a database whose partition management has never run: far more partitions than one call
        /// creates (180). The service's partition creation creates every one of them, in at least two calls committed
        /// separately - the partitions carry as many creating transactions as the service made calls, none with more than
        /// 180 - and pins the interval and start it was given.
        /// </summary>
        [Fact]
        public async Task PostgreSQL_PartitionCreation_WithMoreToCreateThanOneCall_CreatesEveryPartition_OneTransactionPerCall()
        {
            var connectionString = ConnectionStringOrSkip("PostgreSQL");
            await using var connection = await OpenPostgreSqlAsync(connectionString);
            await RefuseUsedDatabaseAsync(connection, "PostgreSQL");
            var snapshot = await CaptureAsync(connection);
            try
            {
                await DropPartitionsCommittedAsync(connection, snapshot.DatedPartitions);
                await connection.ExecuteAsync(@"DELETE FROM gda.""DigPartitionInfo"";");
                var tables = await PartitionedTablesAsync(connection);
                var today = DateTime.SpecifyKind(DateTime.UtcNow.Date, DateTimeKind.Unspecified);
                var horizon = MonthStart(2).AddDays(-1);
                var expected = tables.SelectMany(table => Enumerable.Range(0, (horizon - today).Days + 1).Select(day => $"{table}_{today.AddDays(day):yyyyMMdd}")).ToHashSet();
                Assert.True(expected.Count > 180, $"Expected more than 180 partitions to create; there are {expected.Count}.");

                var service = CreateService("PostgreSQL", connectionString, "daily", 90);
                using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
                var calls = await service.ManagePartitionsAsync(today, cancellationTokenSource);

                var created = await DatedPartitionsAsync(connection);
                Assert.Equal(expected, created.Select(partition => partition.PartitionName).ToHashSet());
                var batches = created.GroupBy(partition => partition.CreatedBy).Select(group => group.Count()).ToList();
                Assert.True(batches.Count >= 2, $"The partitions were created by {batches.Count} transaction(s); expected at least 2.");
                Assert.Equal(calls, batches.Count);
                Assert.All(batches, batch => Assert.InRange(batch, 1, 180));
                var pinned = Assert.Single(await PartitionInfoAsync(connection, "PostgreSQL"));
                Assert.Equal(("daily", today), (pinned.InitialPartitionInterval, pinned.InitialMinDateTimeUtc));
            }
            finally
            {
                await RestoreAsync(connection, snapshot);
            }
        }

        /// <summary>
        /// On SQL Server the service's partition creation is one call of the procedure, as before, which creates the
        /// boundaries through the end of next month.
        /// </summary>
        [Fact]
        public async Task SQLServer_PartitionCreation_IsOneCall()
        {
            var connectionString = ConnectionStringOrSkip("SQLServer");
            using var connection = UnitOfWorkPartialCommitDatabaseTests.OpenConnection("SQLServer", connectionString);
            await RefuseUsedDatabaseAsync(connection, "SQLServer");
            var boundariesBefore = await MSSQLBoundariesAsync(connection);
            var infoBefore = await PartitionInfoAsync(connection, "SQLServer");
            var recorded = infoBefore.FirstOrDefault();
            try
            {
                var service = CreateService("SQLServer", connectionString, recorded?.InitialPartitionInterval ?? "monthly", 90);
                using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

                var calls = await service.ManagePartitionsAsync(recorded?.InitialMinDateTimeUtc ?? DateTime.UtcNow.Date, cancellationTokenSource);

                Assert.Equal(1, calls);
                Assert.True((await MSSQLBoundariesAsync(connection)).Max() >= MonthStart(1), "The boundaries do not reach next month.");
                Assert.Single(await PartitionInfoAsync(connection, "SQLServer"));
            }
            finally
            {
                // Merge away the boundaries the call created - their partitions are empty - and delete the row it pinned.
                foreach (var boundary in (await MSSQLBoundariesAsync(connection)).Except(boundariesBefore))
                {
                    await connection.ExecuteAsync($"ALTER PARTITION FUNCTION [{MSSQLPartitionFunctionName}]() MERGE RANGE (CONVERT(datetime2(7), @Boundary, 121));",
                        new { Boundary = boundary.ToString("yyyy-MM-dd HH:mm:ss.fffffff") });
                }
                await connection.ExecuteAsync("DELETE FROM [gda].[DigPartitionInfo] WHERE NOT ([id] IN @Ids);", new { Ids = infoBefore.Select(row => row.id).DefaultIfEmpty(-1).ToArray() });
                Assert.Equal(boundariesBefore, await MSSQLBoundariesAsync(connection));
                Assert.Equal(infoBefore, await PartitionInfoAsync(connection, "SQLServer"));
            }
        }

        /// <summary>
        /// Thirteen months of partitions before this month on PostgreSQL - 169 with thirteen tables, more than one call
        /// retires (100) - and a retention window ending on the first of this month: the service's retirement calls the
        /// function until it reports that none remain, in at least two calls, logs every report row, each call's as it
        /// returns, and leaves nothing retirable. The statement and its one parameter object are the ones pinned here.
        /// </summary>
        [Fact]
        public async Task PostgreSQL_PartitionRetirement_WithMoreToRetireThanOneCall_RetiresEverything_LoggingEachCallsReport()
        {
            var connectionString = ConnectionStringOrSkip("PostgreSQL");
            await using var connection = await OpenPostgreSqlAsync(connectionString);
            await RefuseUsedDatabaseAsync(connection, "PostgreSQL");
            var snapshot = await CaptureAsync(connection);
            try
            {
                await DropPartitionsCommittedAsync(connection, snapshot.DatedPartitions);
                await connection.ExecuteAsync(@"DELETE FROM gda.""DigPartitionInfo"";");
                await CreatePartitionsCommittedAsync(connection, MonthStart(-13), "monthly");
                var cutoff = MonthStart(0);
                var retirable = (await DatedPartitionsAsync(connection)).Where(partition => partition.PeriodStart < cutoff).ToList();
                Assert.True(retirable.Count > 100, $"Expected more than 100 retirable partitions; there are {retirable.Count}.");

                var names = new DIGAdapterDatabaseObjectNames();
                Assert.Equal(@"SELECT * FROM ""gda"".""spRetireDigPartitions""(@OlderThan::timestamp without time zone, @Execute::boolean, @MaxPartitionsToRetire::integer);",
                    DigMaintenanceService.BuildRetirePartitionsSql(ConnectionInfo.DataAccessProviderType.PostgreSQL, names.SpRetireDigPartitionsName));
                var parameters = DIGPartitionBatchLoopTests.PropertiesOf(DigMaintenanceService.BuildRetirePartitionsParameters(ConnectionInfo.DataAccessProviderType.PostgreSQL, cutoff));
                Assert.Equal(new[] { "Execute", "MaxPartitionsToRetire", "OlderThan" }, parameters.Keys.OrderBy(key => key, StringComparer.Ordinal));
                Assert.Equal(100, parameters["MaxPartitionsToRetire"]);

                var service = CreateService("PostgreSQL", connectionString, "monthly", (DateTime.UtcNow.Date - cutoff).Days);
                using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
                int calls;
                IList<string> events;
                using (var capture = new InfoLogCapture(ServiceLoggerName))
                {
                    calls = await service.RetirePartitionsAsync(cancellationTokenSource);
                    events = capture.Events;
                }

                Assert.Equal(retirable.Count / 100 + 1, calls);
                var database = connection.Database;
                var summaries = Enumerable.Range(0, events.Count).Where(index => events[index].StartsWith($"Info|> [{database}] ", StringComparison.Ordinal)).ToList();
                Assert.Equal(calls, summaries.Count);
                Assert.All(summaries.SkipLast(1), index => Assert.Contains(" - more may remain; call again", events[index]));
                Assert.DoesNotContain("more remain", events[summaries.Last()]);
                var retired = Enumerable.Range(0, events.Count).Where(index => events[index].StartsWith("Info|> [gda.\"", StringComparison.Ordinal) && events[index].Contains("] RETIRED - detached and dropped: ")).ToList();
                Assert.Equal(retirable.Select(partition => $"Info|> [gda.\"{partition.PartitionName}\"]").ToHashSet(),
                    retired.Select(index => events[index][..events[index].IndexOf(']', StringComparison.Ordinal)] + "]").ToHashSet());
                // Each call's report is logged when that call returns, before the next call starts: the first call's 100
                // rows and its summary, then the line saying it is calling again, then the next call's rows.
                var callingAgain = events.Select((line, index) => (line, index)).Where(pair => pair.line.StartsWith("Info|Partition retirement: call 1 of gda.spRetireDigPartitions retired a full batch of partitions, so more may remain.", StringComparison.Ordinal)).Select(pair => pair.index).Single();
                Assert.True(retired[99] < summaries[0] && summaries[0] < callingAgain && callingAgain < retired[100],
                    "The first call's report was not logged in full before the second call's.");
                Assert.Contains(events, line => line.StartsWith("Info|Starting partition retirement.", StringComparison.Ordinal));
                Assert.Contains(events, line => line.StartsWith("Info|Partition retirement completed successfully. Duration", StringComparison.Ordinal));

                Assert.DoesNotContain(await DatedPartitionsAsync(connection), partition => partition.PeriodStart < cutoff);
            }
            finally
            {
                await RestoreAsync(connection, snapshot);
            }
        }

        /// <summary>
        /// On SQL Server the service's retirement is one call of the procedure, as before - here with a cutoff below every
        /// boundary, so that it changes nothing - and its statement and parameters are those it has always had.
        /// </summary>
        [Fact]
        public async Task SQLServer_PartitionRetirement_IsOneCall()
        {
            var connectionString = ConnectionStringOrSkip("SQLServer");
            using var connection = UnitOfWorkPartialCommitDatabaseTests.OpenConnection("SQLServer", connectionString);
            await RefuseUsedDatabaseAsync(connection, "SQLServer");
            var boundariesBefore = await MSSQLBoundariesAsync(connection);
            Assert.NotEmpty(boundariesBefore);

            var names = new DIGAdapterDatabaseObjectNames();
            Assert.Equal("EXEC [gda].[spRetireDigPartitions] @OlderThan = @OlderThan, @Execute = @Execute;",
                DigMaintenanceService.BuildRetirePartitionsSql(ConnectionInfo.DataAccessProviderType.SQLServer, names.SpRetireDigPartitionsName));
            var parameters = DIGPartitionBatchLoopTests.PropertiesOf(DigMaintenanceService.BuildRetirePartitionsParameters(ConnectionInfo.DataAccessProviderType.SQLServer, DateTime.UtcNow.Date));
            Assert.Equal(new[] { "Execute", "OlderThan" }, parameters.Keys.OrderBy(key => key, StringComparer.Ordinal));

            var olderThan = boundariesBefore.Min().Date.AddDays(-1);
            var service = CreateService("SQLServer", connectionString, "monthly", (DateTime.UtcNow.Date - olderThan).Days);
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            int calls;
            IList<string> events;
            using (var capture = new InfoLogCapture(ServiceLoggerName))
            {
                calls = await service.RetirePartitionsAsync(cancellationTokenSource);
                events = capture.Events;
            }

            Assert.Equal(1, calls);
            var summary = Assert.Single(events, line => line.StartsWith($"Info|> [{connection.Database}] ", StringComparison.Ordinal));
            Assert.Contains("Nothing to retire", summary);
            Assert.Equal(boundariesBefore, await MSSQLBoundariesAsync(connection));
        }
    }
}
