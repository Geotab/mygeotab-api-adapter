using Moq;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using NLog;
using Npgsql;
using Polly;
using Polly.Utilities;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The commands the gcap writes and the rule resolver run on a unit of work's transaction have no command wrap: the
    /// transaction policy that runs the unit of work owns their retries, and allows every command on its transaction
    /// longer on a retry for a command timeout (<see cref="DatabaseResilienceHelper.GetCommandTimeoutSeconds"/>). Each
    /// case runs a command in a unit of work whose first attempt ends in a command timeout, and checks the timeout the
    /// command is given in each attempt: the base timeout, then 300 seconds more. A command given the base timeout
    /// again would end the retried unit of work in the same timeout, ten times, and stop the adapter.
    /// </summary>
    [Collection(nameof(PollyClockTestCollection))]
    public sealed class GcapUnitOfWorkCommandTimeoutTests : IDisposable
    {
        const int BaseTimeoutSeconds = 30;
        static readonly Logger TestLogger = LogManager.GetCurrentClassLogger();
        static readonly DateTime T = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);

        public GcapUnitOfWorkCommandTimeoutTests()
        {
            SystemClock.SleepAsync = (_, _) => Task.CompletedTask;
        }

        public void Dispose()
        {
            SystemClock.Reset();
        }

        static int Extended(int retries) => Math.Min(BaseTimeoutSeconds + DatabaseResilienceHelper.TimeoutSecondsToAddOnEachCommandRetryAttempt * retries, DatabaseResilienceHelper.MaxTimeoutSeconds);

        // What BaseRepository makes of a command that ran out of time.
        static Exception CommandTimeout() => new DatabaseConnectionException("Exception encountered while attempting database operation.", new Exception("Execution Timeout Expired. The timeout period elapsed prior to completion of the operation or the server is not responding."));

        /// <summary>
        /// Runs <paramref name="command"/> as the unit of work's first attempt, which then ends in a command timeout, and as its
        /// retry. Each command stores the timeout it was given in <paramref name="timeouts"/>.
        /// </summary>
        static async Task RunInAUnitOfWorkRetriedOnceAsync(Func<Task> command)
        {
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger);
            var attempts = 0;
            await policy.ExecuteAsync(async _ =>
            {
                attempts++;
                await command();
                if (attempts == 1)
                {
                    throw CommandTimeout();
                }
            }, new Context());
            Assert.Equal(2, attempts);
        }

        // What SqlClient's rollback throws after a command timeout broke the connection: it replaces the timeout, nests
        // nothing, and the transaction policy takes it for a lost connection.
        static Exception RollbackFailureAfterTheTimeoutBrokeTheConnection() => new InvalidOperationException("This SqlTransaction has completed; it is no longer usable.");

        /// <summary>
        /// Runs <paramref name="command"/> as the unit of work's first attempt, where it times out, and the attempt then fails as
        /// a service's does when its rollback fails after the timeout broke the connection: with the rollback's failure, which
        /// replaces the timeout. Returns the timeout that every command on the transaction is given in the second attempt,
        /// which is longer only if the policy counted the first attempt as a command timeout, not as a lost connection.
        /// </summary>
        static async Task<int> TimeoutGivenAfterATimeoutThatTheRollbackReplacedAsync(Func<Task> command)
        {
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger);
            var attempts = 0;
            var timeoutInSecondAttempt = 0;
            await policy.ExecuteAsync(async _ =>
            {
                attempts++;
                if (attempts == 1)
                {
                    try
                    {
                        await command();
                    }
                    catch (Exception exception)
                    {
                        Assert.True(DatabaseResilienceHelper.IsCommandTimeout(exception), $"The command should have timed out: {exception}");
                        throw RollbackFailureAfterTheTimeoutBrokeTheConnection();
                    }
                    Assert.Fail("The command should have timed out.");
                }
                timeoutInSecondAttempt = DatabaseResilienceHelper.GetCommandTimeoutSeconds(BaseTimeoutSeconds, true);
            }, new Context());
            Assert.Equal(2, attempts);
            return timeoutInSecondAttempt;
        }

        static Mock<IGcapManifestWriter> CreateTimingOutWriter()
        {
            var writer = new Mock<IGcapManifestWriter>();
            writer.Setup(w => w.InsertBatchEntryAsync(It.IsAny<DbConnection>(), It.IsAny<DbTransaction>(), It.IsAny<DataAccessProviderType>(), It.IsAny<GcapManifestEntry>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(CommandTimeout());
            writer.Setup(w => w.ReadDatabaseUtcNowAsync(It.IsAny<DbConnection>(), It.IsAny<DbTransaction>(), It.IsAny<DataAccessProviderType>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(CommandTimeout());
            return writer;
        }

        static Mock<IDatabaseUnitOfWorkContext> CreateContext()
        {
            var context = new Mock<IDatabaseUnitOfWorkContext>();
            context.SetupGet(c => c.ProviderType).Returns(DataAccessProviderType.PostgreSQL);
            context.SetupGet(c => c.TimeoutSecondsForDatabaseTasks).Returns(BaseTimeoutSeconds);
            context.Setup(c => c.GetNpgsqlConnection()).Returns(new NpgsqlConnection());
            return context;
        }

        static Mock<IGcapManifestWriter> CreateWriter(List<int> timeouts)
        {
            var writer = new Mock<IGcapManifestWriter>();
            writer.Setup(w => w.InsertBatchEntryAsync(It.IsAny<DbConnection>(), It.IsAny<DbTransaction>(), It.IsAny<DataAccessProviderType>(), It.IsAny<GcapManifestEntry>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .Callback<DbConnection, DbTransaction, DataAccessProviderType, GcapManifestEntry, int, CancellationToken>((_, _, _, _, timeout, _) => timeouts.Add(timeout))
                .Returns(Task.CompletedTask);
            writer.Setup(w => w.ReadDatabaseUtcNowAsync(It.IsAny<DbConnection>(), It.IsAny<DbTransaction>(), It.IsAny<DataAccessProviderType>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .Callback<DbConnection, DbTransaction, DataAccessProviderType, int, CancellationToken>((_, _, _, timeout, _) => timeouts.Add(timeout))
                .ReturnsAsync(T);
            return writer;
        }

        [Fact]
        public async Task RecordInsertOnlyFeedBatchAsync_IsGivenTheLongerTimeoutOnARetry()
        {
            var timeouts = new List<int>();
            var recorder = new GcapBatchManifestRecorder(CreateWriter(timeouts).Object);
            var context = CreateContext();
            var stream = GcapStreamCatalog.GetByTableName("BinaryData2");
            var entry = GcapManifestEntry.ForInsertOnlyFeed(stream, 1, 1, T, T, GcapLocatorChooser.ChooseForWindowsOnly(stream, new[] { T }));

            await RunInAUnitOfWorkRetriedOnceAsync(() => recorder.RecordInsertOnlyFeedBatchAsync(context.Object, entry, TestContext.Current.CancellationToken));

            Assert.Equal(new[] { Extended(0), Extended(1) }, timeouts);
        }

        [Fact]
        public async Task RecordMergeAsync_IsGivenTheLongerTimeoutOnARetry()
        {
            var timeouts = new List<int>();
            var recorder = new GcapBatchManifestRecorder(CreateWriter(timeouts).Object);
            var context = CreateContext();
            var entry = GcapManifestEntry.ForPartitionedUpsert(GcapStreamCatalog.GetByTableName("Trips2"), 1, 1, T, T, T, T);

            await RunInAUnitOfWorkRetriedOnceAsync(() => recorder.RecordMergeAsync(context.Object, entry, TestContext.Current.CancellationToken));

            Assert.Equal(new[] { Extended(0), Extended(1) }, timeouts);
        }

        [Fact]
        public async Task ReadDatabaseUtcNowAsync_IsGivenTheLongerTimeoutOnARetry()
        {
            var timeouts = new List<int>();
            var recorder = new GcapBatchManifestRecorder(CreateWriter(timeouts).Object);
            var context = CreateContext();

            await RunInAUnitOfWorkRetriedOnceAsync(() => recorder.ReadDatabaseUtcNowAsync(context.Object, TestContext.Current.CancellationToken));

            Assert.Equal(new[] { Extended(0), Extended(1) }, timeouts);
        }

        [Fact]
        public async Task CreateAnnounceCommand_IsGivenTheLongerTimeoutOnARetry()
        {
            var timeouts = new List<int?>();
            var context = CreateContext();

            await RunInAUnitOfWorkRetriedOnceAsync(() =>
            {
                timeouts.Add(GcapWriterStatusStore.CreateAnnounceCommand(context.Object, null, "TripProcessor2", "ADAPTER-HOST-1", 5, TestContext.Current.CancellationToken).CommandTimeout);
                return Task.CompletedTask;
            });

            Assert.Equal(new int?[] { Extended(0), Extended(1) }, timeouts);
        }

        [Fact]
        public async Task ResolveAsync_IsGivenTheLongerTimeoutOnARetry()
        {
            var connection = new TimeoutRecordingConnection();
            var context = CreateContext();
            context.Setup(c => c.GetConnection()).Returns(connection);
            context.Setup(c => c.GetTransaction()).Returns((DbTransaction)null);
            var resolver = new ExceptionEventRuleIdResolver();

            await RunInAUnitOfWorkRetriedOnceAsync(() => resolver.ResolveAsync(context.Object, T, TestContext.Current.CancellationToken));

            Assert.Equal(new[] { Extended(0), Extended(1) }, connection.Timeouts);
        }

        // On SQL Server a command timeout can break the connection, and the service's rollback then fails and replaces the
        // timeout. Each of these commands records its timeout, as a command wrap does, so that the attempt still counts as a
        // command timeout: the retry gives every command 300 seconds more. Counted as a lost connection, it would give the
        // same timeout again, and a command that needs longer would time out on every attempt until the lost-connection cap
        // stopped the adapter.

        [Fact]
        public async Task RecordInsertOnlyFeedBatchAsync_ATimeoutThatTheRollbackReplaces_IsCountedAsATimeout()
        {
            var recorder = new GcapBatchManifestRecorder(CreateTimingOutWriter().Object);
            var context = CreateContext();
            var stream = GcapStreamCatalog.GetByTableName("BinaryData2");
            var entry = GcapManifestEntry.ForInsertOnlyFeed(stream, 1, 1, T, T, GcapLocatorChooser.ChooseForWindowsOnly(stream, new[] { T }));

            Assert.Equal(Extended(1), await TimeoutGivenAfterATimeoutThatTheRollbackReplacedAsync(() => recorder.RecordInsertOnlyFeedBatchAsync(context.Object, entry, TestContext.Current.CancellationToken)));
        }

        [Fact]
        public async Task RecordMergeAsync_ATimeoutThatTheRollbackReplaces_IsCountedAsATimeout()
        {
            var recorder = new GcapBatchManifestRecorder(CreateTimingOutWriter().Object);
            var context = CreateContext();
            var entry = GcapManifestEntry.ForPartitionedUpsert(GcapStreamCatalog.GetByTableName("Trips2"), 1, 1, T, T, T, T);

            Assert.Equal(Extended(1), await TimeoutGivenAfterATimeoutThatTheRollbackReplacedAsync(() => recorder.RecordMergeAsync(context.Object, entry, TestContext.Current.CancellationToken)));
        }

        [Fact]
        public async Task ReadDatabaseUtcNowAsync_ATimeoutThatTheRollbackReplaces_IsCountedAsATimeout()
        {
            var recorder = new GcapBatchManifestRecorder(CreateTimingOutWriter().Object);
            var context = CreateContext();

            Assert.Equal(Extended(1), await TimeoutGivenAfterATimeoutThatTheRollbackReplacedAsync(() => recorder.ReadDatabaseUtcNowAsync(context.Object, TestContext.Current.CancellationToken)));
        }

        [Fact]
        public async Task ResolveAsync_ATimeoutThatTheRollbackReplaces_IsCountedAsATimeout()
        {
            var connection = new TimeoutRecordingConnection { Failure = CommandTimeout() };
            var context = CreateContext();
            context.Setup(c => c.GetConnection()).Returns(connection);
            context.Setup(c => c.GetTransaction()).Returns((DbTransaction)null);
            var resolver = new ExceptionEventRuleIdResolver();

            Assert.Equal(Extended(1), await TimeoutGivenAfterATimeoutThatTheRollbackReplacedAsync(() => resolver.ResolveAsync(context.Object, T, TestContext.Current.CancellationToken)));
        }

        [Fact]
        public async Task TheCommands_OutsideAUnitOfWorkRetry_AreGivenTheBaseTimeout()
        {
            var timeouts = new List<int>();
            var recorder = new GcapBatchManifestRecorder(CreateWriter(timeouts).Object);
            var context = CreateContext();

            await recorder.ReadDatabaseUtcNowAsync(context.Object, TestContext.Current.CancellationToken);
            await recorder.ReadDatabaseUtcNowAsync(context.Object, TestContext.Current.CancellationToken);

            Assert.Equal(new[] { BaseTimeoutSeconds, BaseTimeoutSeconds }, timeouts);
        }

        /// <summary>
        /// A connection whose commands run nothing: each records the timeout it was given when executed, and a reader returns
        /// the one row spResolveExceptionEvents2RuleIds returns when it resolved nothing.
        /// </summary>
        sealed class TimeoutRecordingConnection : DbConnection
        {
            public List<int> Timeouts { get; } = new();

            /// <summary>
            /// The exception each command throws when executed, if any, after recording its timeout.
            /// </summary>
            public Exception Failure { get; init; }

            public override string ConnectionString { get; set; } = string.Empty;
            public override string Database => "test";
            public override string DataSource => "test";
            public override string ServerVersion => "0";
            public override ConnectionState State => ConnectionState.Open;
            public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();
            public override void Close() { }
            public override void Open() { }
            protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();
            protected override DbCommand CreateDbCommand() => new TimeoutRecordingCommand(this);
        }

        sealed class TimeoutRecordingCommand(TimeoutRecordingConnection connection) : DbCommand
        {
            // Holds the text and the parameters, which the code under test sets as Npgsql types.
            readonly NpgsqlCommand inner = new();

            public override string CommandText { get => inner.CommandText; set => inner.CommandText = value; }
            public override int CommandTimeout { get; set; }
            public override CommandType CommandType { get; set; } = CommandType.Text;
            public override bool DesignTimeVisible { get; set; }
            public override UpdateRowSource UpdatedRowSource { get; set; }
            protected override DbConnection DbConnection { get; set; } = connection;
            protected override DbParameterCollection DbParameterCollection => inner.Parameters;
            protected override DbTransaction DbTransaction { get; set; }
            public override void Cancel() { }
            public override void Prepare() { }
            protected override DbParameter CreateDbParameter() => inner.CreateParameter();

            public override int ExecuteNonQuery()
            {
                connection.Timeouts.Add(CommandTimeout);
                return 1;
            }

            public override object ExecuteScalar()
            {
                connection.Timeouts.Add(CommandTimeout);
                return 1;
            }

            protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
            {
                connection.Timeouts.Add(CommandTimeout);
                if (connection.Failure != null)
                {
                    throw connection.Failure;
                }
                var table = new DataTable();
                table.Columns.Add("ResolvedCount", typeof(long));
                table.Columns.Add("ActiveFromMin", typeof(DateTime));
                table.Columns.Add("ActiveFromMax", typeof(DateTime));
                table.Rows.Add(0L, DBNull.Value, DBNull.Value);
                return table.CreateDataReader();
            }
        }
    }
}
