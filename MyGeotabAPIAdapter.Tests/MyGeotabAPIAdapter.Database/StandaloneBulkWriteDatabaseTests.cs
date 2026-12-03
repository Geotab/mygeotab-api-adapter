using Dapper;
using Dapper.Contrib.Extensions;
using Microsoft.Data.SqlClient;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.EntityPersisters;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Logging;
using NLog;
using NLog.Config;
using NLog.Targets;
using Npgsql;
using Polly;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Tests.UnitOfWorkPartialCommitDatabaseTests;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// A row of the table that <see cref="StandaloneBulkWriteDatabaseTests"/> creates for its bulk inserts and drops afterwards.
    /// The key is the only column, so that a row sent twice is a primary key violation.
    /// </summary>
    [Table(TableName)]
    public class DbStandaloneBulkWriteTestRow : IDbEntity
    {
        public const string TableName = "StandaloneBulkWriteTestRows";

        /// <inheritdoc/>
        [Write(false)]
        public string DatabaseTableName => TableName;

        /// <inheritdoc/>
        [Write(false)]
        public Common.DatabaseWriteOperationType DatabaseWriteOperationType { get; set; }

        public long Value { get; set; }
    }

    /// <summary>
    /// A row of the keyed table that <see cref="StandaloneBulkWriteDatabaseTests"/> creates for its bulk updates and drops
    /// afterwards: keyed by <c>id</c>, as the tables that the entity persister bulk-updates and bulk-deletes are.
    /// </summary>
    [Table(TableName)]
    public class DbStandaloneBulkWriteTestKeyedRow : IDbEntity
    {
        public const string TableName = "StandaloneBulkWriteTestKeyedRows";

        /// <inheritdoc/>
        [Write(false)]
        public string DatabaseTableName => TableName;

        /// <inheritdoc/>
        [Write(false)]
        public Common.DatabaseWriteOperationType DatabaseWriteOperationType { get; set; }

        [ExplicitKey]
        public long id { get; set; }

        public long Value { get; set; }
    }

    /// <summary>
    /// A row of the PostgreSQL table that <see cref="StandaloneBulkWriteDatabaseTests"/> creates and drops afterwards, whose
    /// <c>Value</c> column is a domain with a CHECK that waits for an advisory lock, so that a second connection can hold up
    /// every statement that writes a value, a COPY into a temporary table made from it included.
    /// </summary>
    [Table(TableName)]
    public class DbStandaloneBulkWriteTestDomainRow : IDbEntity
    {
        public const string TableName = "StandaloneBulkWriteTestDomainRows";

        /// <inheritdoc/>
        [Write(false)]
        public string DatabaseTableName => TableName;

        /// <inheritdoc/>
        [Write(false)]
        public Common.DatabaseWriteOperationType DatabaseWriteOperationType { get; set; }

        [ExplicitKey]
        public long id { get; set; }

        public long Value { get; set; }
    }

    /// <summary>
    /// A row of a table that <see cref="StandaloneBulkWriteDatabaseTests"/> makes sure does not exist, so that the first step of a
    /// bulk write to it fails.
    /// </summary>
    [Table(TableName)]
    public class DbStandaloneBulkWriteTestMissingRow : IDbEntity
    {
        public const string TableName = "StandaloneBulkWriteTestMissingRows";

        /// <inheritdoc/>
        [Write(false)]
        public string DatabaseTableName => TableName;

        /// <inheritdoc/>
        [Write(false)]
        public Common.DatabaseWriteOperationType DatabaseWriteOperationType { get; set; }

        [ExplicitKey]
        public long id { get; set; }

        public long Value { get; set; }
    }

    /// <summary>
    /// Bulk writes on a standalone connection, against a real database, run as the location services run theirs: inside the
    /// transaction retry policy, with no unit of work. A standalone bulk write must never leave its connection open when it
    /// fails, and a step that times out has to be given more time on a later attempt, on a connection that the timeout didn't
    /// break, without sending its rows twice and without running into what a failed attempt left behind.
    /// <para>
    /// The command timeout is 3 seconds, standing in for TimeoutSecondsForDatabaseTasks; on PostgreSQL the connection string's
    /// own Command Timeout is set to the same 3 seconds, as in <see cref="TimeoutRetryDatabaseTests"/>. Each test gives the
    /// standalone connections a pooled connection string with an Application Name of its own, so that it can clear their pool
    /// and, on PostgreSQL, count their sessions on the server. A statement is held up by a lock that a second connection, on the
    /// unchanged connection string, holds for a while. That a step was retried after a timeout is told by the command wrap's
    /// warning, captured from the log for the test's own calls only. On PostgreSQL, which statement was held up, and which
    /// sessions the attempts ran on, is told by sampling pg_stat_activity for the test's Application Name while it runs.
    /// </para>
    /// <para>
    /// Every test has a time limit, well above its normal run time, so that a bulk write that never ends - one that waits
    /// forever for a connection that an earlier attempt never gave back, say - fails the test instead of holding up the run.
    /// </para>
    /// <para>
    /// Opt-in, like <see cref="UnitOfWorkPartialCommitDatabaseTests"/>, and through the same environment variables: a test is
    /// skipped without a connection string. Each test creates the table it uses - and, on PostgreSQL, the function and domain
    /// that the table's CHECK needs - and drops them afterwards; it touches nothing else in the database. On PostgreSQL,
    /// counting sessions needs the login to see its other sessions, which it does. On SQL Server that would need VIEW SERVER
    /// STATE, so a connection left open is found from the client instead: the standalone connections' pool holds one, and a
    /// connection that was never given back leaves it with none to give.
    /// </para>
    /// </summary>
    [Collection(nameof(TimeoutRetryDatabaseTestCollection))]
    public class StandaloneBulkWriteDatabaseTests
    {
        const int CommandTimeoutSeconds = 3;
        const int MaxAttemptsBeforeTheTestStops = 3;
        // Two bulk copy batches on SQL Server (GenericEntityPersister sends 10,000 rows per batch); the blocked key is in the second.
        const int BulkRowCount = 15000;
        const long BlockedValue = 12000;
        const int KeyedRowCount = 1000;
        const long LockedKeyedRowId = 500;
        // The advisory lock that the domain's CHECK waits for.
        const long AdvisoryLockKey = 7316204155;
        const string DomainName = "StandaloneBulkWriteTestWaitBigint";
        const string DomainCheckFunctionName = "fnStandaloneBulkWriteTestWait";
        // The time limits of the tests: a test whose bulk write fails at once normally takes a second or less; one held up by a
        // lock for 30 seconds, about 31 seconds.
        const int QuickTestTimeoutMilliseconds = 180_000;
        const int HeldUpTestTimeoutMilliseconds = 300_000;
        static readonly TimeSpan SessionsEndWithin = TimeSpan.FromSeconds(10);
        static readonly TimeSpan SessionSampleInterval = TimeSpan.FromMilliseconds(200);
        static readonly Logger TestLogger = LogManager.GetCurrentClassLogger();

        sealed class TestConnectionInfoContainer(ConnectionInfo adapterDatabaseConnectionInfo) : IAdapterDatabaseConnectionInfoContainer
        {
            public ConnectionInfo AdapterDatabaseConnectionInfo { get; } = adapterDatabaseConnectionInfo;
        }

        /// <summary>
        /// The outcome of a standalone bulk write run inside the transaction retry policy: how many attempts it took, what each
        /// failed attempt failed with, and what the policy finally threw, if anything.
        /// </summary>
        sealed record Outcome(int Attempts, IReadOnlyList<Exception> Failures, Exception Thrown);

        /// <summary>
        /// Captures, until disposed, the warnings with which a command wrap retries a command after a timeout - only those logged
        /// by the test's own calls, which it tells apart by a scope property pushed for the duration.
        /// </summary>
        sealed class CommandRetryCapture : IDisposable
        {
            const string ScopePropertyName = "StandaloneBulkWriteTestRun";
            const string CommandRetryText = "Retrying command";
            readonly string runId = Guid.NewGuid().ToString("N");
            readonly LoggingConfiguration configuration;
            readonly LoggingRule rule;
            readonly MemoryTarget target;
            readonly IDisposable scope;

            public CommandRetryCapture()
            {
                target = new MemoryTarget($"{nameof(CommandRetryCapture)}{runId}") { Layout = $"${{scopeproperty:item={ScopePropertyName}}}|${{message}}" };
                rule = new LoggingRule("*", NLog.LogLevel.Warn, NLog.LogLevel.Warn, target);
                configuration = LogManager.Configuration ?? new LoggingConfiguration();
                configuration.AddTarget(target);
                // Insert the rule first, so that no final rule in the existing configuration can stop it from seeing a warning.
                configuration.LoggingRules.Insert(0, rule);
                LogManager.Configuration = configuration;
                scope = ScopeContext.PushProperty(ScopePropertyName, runId);
            }

            /// <summary>
            /// The command wrap's retry warnings logged by the test's calls, in the order logged.
            /// </summary>
            public IReadOnlyList<string> CommandRetries => target.Logs.ToList()
                .Where(log => log.StartsWith($"{runId}|", StringComparison.Ordinal) && log.Contains(CommandRetryText, StringComparison.Ordinal))
                .Select(log => log[(runId.Length + 1)..])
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
        /// A session, on PostgreSQL, as one sample of pg_stat_activity saw it: its backend's process id and start time, which
        /// together tell one session from another, the statement it was running or ran last, and what it was waiting for, if anything.
        /// </summary>
        sealed class SessionSample
        {
            public int Pid { get; set; }
            public DateTime? BackendStart { get; set; }
            public string Query { get; set; }
            public string WaitEventType { get; set; }
            public string WaitEvent { get; set; }

            /// <summary>
            /// Whether the session was waiting for a lock - for the advisory lock, if <paramref name="advisoryOnly"/> - in a statement
            /// that starts with <paramref name="statementStart"/>.
            /// </summary>
            public bool IsWaitingForALockIn(string statementStart, bool advisoryOnly = false) =>
                WaitEventType == "Lock" && (!advisoryOnly || WaitEvent == "advisory")
                && Query != null && Query.TrimStart().StartsWith(statementStart, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Samples, on PostgreSQL, from a connection on <paramref name="connectionString"/>, whose own Application Name is a different
        /// one, every <see cref="SessionSampleInterval"/> until <paramref name="cancellationToken"/> is cancelled, the sessions whose
        /// Application Name is <paramref name="applicationName"/>, and returns every sample taken, in the order taken.
        /// </summary>
        static async Task<IReadOnlyList<SessionSample>> SampleSessionsAsync(string connectionString, string applicationName, CancellationToken cancellationToken)
        {
            var sessionSamples = new List<SessionSample>();
            using var connection = OpenConnection("PostgreSQL", connectionString);
            while (!cancellationToken.IsCancellationRequested)
            {
                sessionSamples.AddRange(await connection.QueryAsync<SessionSample>(
                    "SELECT pid AS Pid, backend_start AS BackendStart, query AS Query, wait_event_type AS WaitEventType, wait_event AS WaitEvent FROM pg_stat_activity WHERE application_name = @ApplicationName;",
                    new { ApplicationName = applicationName }));
                try
                {
                    await Task.Delay(SessionSampleInterval, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
            return sessionSamples;
        }

        /// <summary>
        /// Runs <paramref name="work"/> while sampling, on PostgreSQL, the sessions whose Application Name is
        /// <paramref name="applicationName"/> (<see cref="SampleSessionsAsync(string, string, CancellationToken)"/>), so that a test
        /// can tell which statement was held up, and which sessions its attempts ran on. Returns the outcome of the
        /// <paramref name="work"/> and every sample taken; on SQL Server, whose sessions the test's login can't see, no samples.
        /// </summary>
        static async Task<(Outcome Outcome, IReadOnlyList<SessionSample> SessionSamples)> WhileSamplingSessionsAsync(string provider, string connectionString, string applicationName, Func<Task<Outcome>> work)
        {
            if (provider != "PostgreSQL")
            {
                return (await work(), null);
            }
            using var stopSampling = new CancellationTokenSource();
            var sampling = SampleSessionsAsync(connectionString, applicationName, stopSampling.Token);
            Outcome outcome;
            try
            {
                outcome = await work();
            }
            finally
            {
                await stopSampling.CancelAsync();
            }
            return (outcome, await sampling);
        }

        /// <summary>
        /// The number of distinct sessions - a backend's process id and start time - in the <paramref name="sessionSamples"/>.
        /// </summary>
        static int DistinctSessionCount(IReadOnlyList<SessionSample> sessionSamples) =>
            sessionSamples.Select(sample => (sample.Pid, sample.BackendStart)).Distinct().Count();

        /// <summary>
        /// The distinct sessions in the <paramref name="sessionSamples"/>, each with the start of every statement it was seen
        /// running and what it was waiting for, for an assertion's message.
        /// </summary>
        static string DescribeSessions(IReadOnlyList<SessionSample> sessionSamples) =>
            $" Sessions seen: {DistinctSessionCount(sessionSamples)}."
            + string.Concat(sessionSamples
                .GroupBy(sample => (sample.Pid, sample.BackendStart))
                .Select(session => $" [pid {session.Key.Pid}, started {session.Key.BackendStart:HH:mm:ss.fff}: "
                    + string.Join("; ", session.Select(sample => $"{StatementStart(sample.Query)} ({sample.WaitEventType}/{sample.WaitEvent})").Distinct())
                    + "]"));

        /// <summary>
        /// The first 20 characters of the <paramref name="statement"/>, enough to tell a COPY, an UPDATE and a DELETE apart.
        /// </summary>
        static string StatementStart(string statement)
        {
            var trimmed = (statement ?? "").Trim();
            return trimmed.Length <= 20 ? trimmed : trimmed[..20];
        }

        static string ConnectionStringForTest(string provider)
        {
            var connectionString = ConnectionStringOrSkip(provider);
            if (provider == "PostgreSQL")
            {
                return new NpgsqlConnectionStringBuilder(connectionString) { CommandTimeout = CommandTimeoutSeconds }.ConnectionString;
            }
            return connectionString;
        }

        /// <summary>
        /// An Application Name of the test's own, short enough for PostgreSQL to keep whole (63 characters).
        /// </summary>
        static string UniqueApplicationName() => $"StandaloneBulkWriteTest-{Guid.NewGuid():N}";

        /// <summary>
        /// <paramref name="connectionString"/> with pooling on and the <paramref name="applicationName"/>, and at most
        /// <paramref name="maxPoolSize"/> connections in its pool and a Connect Timeout of <paramref name="connectTimeoutSeconds"/> (SQL
        /// Server only) if given: the connection string for the standalone connections.
        /// On PostgreSQL, <paramref name="noResetOnClose"/> turns off the reset of a connection given back to the pool, which would
        /// otherwise discard the session's temporary tables.
        /// </summary>
        static string StandaloneConnectionString(string provider, string connectionString, string applicationName, int? maxPoolSize = null, bool noResetOnClose = false, int? connectTimeoutSeconds = null)
        {
            if (provider == "PostgreSQL")
            {
                var npgsqlConnectionStringBuilder = new NpgsqlConnectionStringBuilder(connectionString) { ApplicationName = applicationName, Pooling = true, NoResetOnClose = noResetOnClose };
                if (maxPoolSize.HasValue)
                {
                    npgsqlConnectionStringBuilder.MaxPoolSize = maxPoolSize.Value;
                }
                return npgsqlConnectionStringBuilder.ConnectionString;
            }
            var sqlConnectionStringBuilder = new SqlConnectionStringBuilder(connectionString) { ApplicationName = applicationName, Pooling = true };
            if (maxPoolSize.HasValue)
            {
                sqlConnectionStringBuilder.MaxPoolSize = maxPoolSize.Value;
            }
            if (connectTimeoutSeconds.HasValue)
            {
                sqlConnectionStringBuilder.ConnectTimeout = connectTimeoutSeconds.Value;
            }
            return sqlConnectionStringBuilder.ConnectionString;
        }

        static IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> CreateContext(string provider, string connectionString)
        {
            var connectionInfo = new ConnectionInfo(connectionString, provider, Databases.AdapterDatabase, CommandTimeoutSeconds);
            return new GenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>(new AdapterDatabaseUnitOfWorkContext(new TestConnectionInfoContainer(connectionInfo)));
        }

        /// <summary>
        /// Clears the pool of the standalone connections opened with <paramref name="standaloneConnectionString"/>: the idle ones
        /// are closed, so that only those never given back to the pool keep a session. On PostgreSQL the pool is that of the
        /// connection string with the raised command timeout, which is what <see cref="ConnectionProvider"/> opens them with.
        /// </summary>
        static void ClearPool(string provider, string standaloneConnectionString)
        {
            if (provider == "PostgreSQL")
            {
                using var npgsqlConnection = new NpgsqlConnection(ConnectionProvider.ConnectionStringWithCommandTimeout(standaloneConnectionString, true));
                NpgsqlConnection.ClearPool(npgsqlConnection);
            }
            else
            {
                using var sqlConnection = new SqlConnection(standaloneConnectionString);
                SqlConnection.ClearPool(sqlConnection);
            }
        }

        /// <summary>
        /// The number of sessions on the server whose Application Name is <paramref name="applicationName"/>, as seen from a
        /// connection on <paramref name="connectionString"/>, whose own Application Name is a different one.
        /// </summary>
        static async Task<int> SessionCountAsync(string provider, string connectionString, string applicationName)
        {
            using var connection = OpenConnection(provider, connectionString);
            return await connection.ExecuteScalarAsync<int>(Sql(provider,
                "SELECT COUNT(*)::int FROM pg_stat_activity WHERE application_name = @ApplicationName;",
                "SELECT COUNT(*) FROM sys.dm_exec_sessions WHERE program_name = @ApplicationName;"), new { ApplicationName = applicationName });
        }

        /// <summary>
        /// Waits, for at most <see cref="SessionsEndWithin"/>, until no session has the <paramref name="applicationName"/>, and
        /// returns the number left.
        /// </summary>
        static async Task<int> WaitForSessionsToEndAsync(string provider, string connectionString, string applicationName)
        {
            var stopwatch = Stopwatch.StartNew();
            var sessionCount = await SessionCountAsync(provider, connectionString, applicationName);
            while (sessionCount > 0 && stopwatch.Elapsed < SessionsEndWithin)
            {
                await Task.Delay(250);
                sessionCount = await SessionCountAsync(provider, connectionString, applicationName);
            }
            return sessionCount;
        }

        /// <summary>
        /// Whether the pool of the SQL Server <paramref name="standaloneConnectionString"/> gives a connection within its Connect
        /// Timeout, and if not, why. With one connection in the pool, it gives none while a connection taken from it was never
        /// given back.
        /// </summary>
        static async Task<(bool Opened, string Failure)> SqlServerPoolGivesAConnectionAsync(string standaloneConnectionString)
        {
            using var sqlConnection = new SqlConnection(standaloneConnectionString);
            try
            {
                await sqlConnection.OpenAsync();
                return (true, null);
            }
            catch (InvalidOperationException ex)
            {
                return (false, ex.Message);
            }
        }

        /// <summary>
        /// Asserts that a connection on <paramref name="connectionString"/> can see a session other than its own, by opening one
        /// with an Application Name of its own: otherwise a count of the standalone connections' sessions would always be 0.
        /// </summary>
        static async Task AssertOtherSessionsAreVisibleAsync(string provider, string connectionString)
        {
            var probeApplicationName = UniqueApplicationName();
            DbConnection probeConnection = provider == "PostgreSQL"
                ? new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connectionString) { ApplicationName = probeApplicationName, Pooling = false }.ConnectionString)
                : new SqlConnection(new SqlConnectionStringBuilder(connectionString) { ApplicationName = probeApplicationName, Pooling = false }.ConnectionString);
            using (probeConnection)
            {
                await probeConnection.OpenAsync();
                var visibleSessions = await SessionCountAsync(provider, connectionString, probeApplicationName);
                Assert.True(visibleSessions == 1, $"The test's login sees {visibleSessions} of its own other sessions, not 1, so it can't count the standalone connections' sessions. On SQL Server that needs VIEW SERVER STATE.");
            }
        }

        static async Task CreateTableAsync(string provider, string connectionString)
        {
            using var connection = OpenConnection(provider, connectionString);
            await connection.ExecuteAsync(Sql(provider,
                @"DROP TABLE IF EXISTS public.""StandaloneBulkWriteTestRows""; CREATE TABLE public.""StandaloneBulkWriteTestRows"" (""Value"" bigint NOT NULL PRIMARY KEY);",
                "DROP TABLE IF EXISTS [dbo].[StandaloneBulkWriteTestRows]; CREATE TABLE [dbo].[StandaloneBulkWriteTestRows] ([Value] bigint NOT NULL CONSTRAINT [PK_StandaloneBulkWriteTestRows] PRIMARY KEY);"));
        }

        static async Task DropTableAsync(string provider, string connectionString)
        {
            using var connection = OpenConnection(provider, connectionString);
            await connection.ExecuteAsync(Sql(provider,
                @"DROP TABLE IF EXISTS public.""StandaloneBulkWriteTestRows"";",
                "DROP TABLE IF EXISTS [dbo].[StandaloneBulkWriteTestRows];"));
        }

        static async Task<long[]> ReadValuesAsync(string provider, string connectionString)
        {
            using var connection = OpenConnection(provider, connectionString);
            var values = await connection.QueryAsync<long>(Sql(provider,
                @"SELECT ""Value"" FROM public.""StandaloneBulkWriteTestRows"" ORDER BY ""Value"";",
                "SELECT [Value] FROM [dbo].[StandaloneBulkWriteTestRows] ORDER BY [Value];"));
            return values.ToArray();
        }

        /// <summary>
        /// Creates the keyed table with <see cref="KeyedRowCount"/> rows, ids 1 to <see cref="KeyedRowCount"/>, each with the value 0.
        /// </summary>
        static async Task CreateKeyedTableAsync(string provider, string connectionString)
        {
            using var connection = OpenConnection(provider, connectionString);
            await connection.ExecuteAsync(Sql(provider,
                @"DROP TABLE IF EXISTS public.""StandaloneBulkWriteTestKeyedRows""; CREATE TABLE public.""StandaloneBulkWriteTestKeyedRows"" (id bigint NOT NULL PRIMARY KEY, ""Value"" bigint NOT NULL);
                  INSERT INTO public.""StandaloneBulkWriteTestKeyedRows"" (id, ""Value"") SELECT g, 0 FROM generate_series(1, @Count) g;",
                @"DROP TABLE IF EXISTS [dbo].[StandaloneBulkWriteTestKeyedRows]; CREATE TABLE [dbo].[StandaloneBulkWriteTestKeyedRows] ([id] bigint NOT NULL CONSTRAINT [PK_StandaloneBulkWriteTestKeyedRows] PRIMARY KEY, [Value] bigint NOT NULL);
                  INSERT INTO [dbo].[StandaloneBulkWriteTestKeyedRows] ([id], [Value]) SELECT TOP (@Count) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), 0 FROM sys.all_objects a CROSS JOIN sys.all_objects b;"),
                new { Count = KeyedRowCount });
        }

        static async Task DropKeyedTableAsync(string provider, string connectionString)
        {
            using var connection = OpenConnection(provider, connectionString);
            await connection.ExecuteAsync(Sql(provider,
                @"DROP TABLE IF EXISTS public.""StandaloneBulkWriteTestKeyedRows"";",
                "DROP TABLE IF EXISTS [dbo].[StandaloneBulkWriteTestKeyedRows];"));
        }

        /// <summary>
        /// The keyed table's values, in the order of their ids.
        /// </summary>
        static async Task<long[]> ReadKeyedValuesAsync(string provider, string connectionString)
        {
            using var connection = OpenConnection(provider, connectionString);
            var values = await connection.QueryAsync<long>(Sql(provider,
                @"SELECT ""Value"" FROM public.""StandaloneBulkWriteTestKeyedRows"" ORDER BY id;",
                "SELECT [Value] FROM [dbo].[StandaloneBulkWriteTestKeyedRows] ORDER BY [id];"));
            return values.ToArray();
        }

        /// <summary>
        /// Drops the table that a test must not find, in case a run left it behind.
        /// </summary>
        static async Task DropMissingTableAsync(string provider, string connectionString)
        {
            using var connection = OpenConnection(provider, connectionString);
            await connection.ExecuteAsync(Sql(provider,
                @"DROP TABLE IF EXISTS public.""StandaloneBulkWriteTestMissingRows"";",
                "DROP TABLE IF EXISTS [dbo].[StandaloneBulkWriteTestMissingRows];"));
        }

        /// <summary>
        /// Creates, on PostgreSQL, the domain table with <see cref="KeyedRowCount"/> rows, ids 1 to <see cref="KeyedRowCount"/>, each
        /// with the value 0. Its <c>Value</c> column is a domain whose CHECK calls a VOLATILE function that takes the advisory lock
        /// <see cref="AdvisoryLockKey"/> shared, for the rest of the transaction: while a second connection holds that lock
        /// exclusively, every statement that writes a value waits. A temporary table created from it with CREATE TABLE AS keeps
        /// the domain, so a COPY into it waits too.
        /// </summary>
        static async Task CreateDomainTableAsync(string connectionString)
        {
            await DropDomainTableAsync(connectionString);
            using var connection = OpenConnection("PostgreSQL", connectionString);
            await connection.ExecuteAsync($@"CREATE FUNCTION public.""{DomainCheckFunctionName}""(bigint) RETURNS boolean LANGUAGE plpgsql VOLATILE AS $$ BEGIN PERFORM pg_advisory_xact_lock_shared({AdvisoryLockKey}); RETURN true; END $$;");
            await connection.ExecuteAsync($@"CREATE DOMAIN public.""{DomainName}"" AS bigint CHECK (public.""{DomainCheckFunctionName}""(VALUE));");
            await connection.ExecuteAsync($@"CREATE TABLE public.""StandaloneBulkWriteTestDomainRows"" (id bigint NOT NULL PRIMARY KEY, ""Value"" public.""{DomainName}"" NOT NULL);
                  INSERT INTO public.""StandaloneBulkWriteTestDomainRows"" (id, ""Value"") SELECT g, 0 FROM generate_series(1, @Count) g;", new { Count = KeyedRowCount });
        }

        static async Task DropDomainTableAsync(string connectionString)
        {
            using var connection = OpenConnection("PostgreSQL", connectionString);
            await connection.ExecuteAsync($@"DROP TABLE IF EXISTS public.""StandaloneBulkWriteTestDomainRows""; DROP DOMAIN IF EXISTS public.""{DomainName}""; DROP FUNCTION IF EXISTS public.""{DomainCheckFunctionName}""(bigint);");
        }

        /// <summary>
        /// The domain table's values, in the order of their ids.
        /// </summary>
        static async Task<long[]> ReadDomainValuesAsync(string connectionString)
        {
            using var connection = OpenConnection("PostgreSQL", connectionString);
            var values = await connection.QueryAsync<long>(@"SELECT ""Value"" FROM public.""StandaloneBulkWriteTestDomainRows"" ORDER BY id;");
            return values.ToArray();
        }

        /// <summary>
        /// Runs <paramref name="work"/> while a second connection holds the locks that <paramref name="postgreSql"/> or
        /// <paramref name="sqlServer"/> takes, in a transaction it holds open, and rolls back after <paramref name="holdFor"/>.
        /// </summary>
        static async Task<Outcome> WhileALockIsHeldAsync(string provider, string connectionString, string postgreSql, string sqlServer, TimeSpan holdFor, Func<Task<Outcome>> work)
        {
            using var connection = OpenConnection(provider, connectionString);
            using var transaction = await connection.BeginTransactionAsync();
            await connection.ExecuteAsync(Sql(provider, postgreSql, sqlServer), null, transaction);
            var release = ReleaseAfterAsync(transaction, holdFor);
            var outcome = await work();
            await release;
            return outcome;
        }

        static async Task ReleaseAfterAsync(DbTransaction transaction, TimeSpan holdFor)
        {
            await Task.Delay(holdFor);
            await transaction.RollbackAsync();
        }

        /// <summary>
        /// Runs <paramref name="work"/> while a second connection holds a lock on <see cref="BlockedValue"/>: it inserts that key in
        /// a transaction it holds open, so that a statement inserting the same key waits for it, and rolls back after
        /// <paramref name="holdFor"/>.
        /// </summary>
        static Task<Outcome> WhileARowLockIsHeldAsync(string provider, string connectionString, TimeSpan holdFor, Func<Task<Outcome>> work) =>
            WhileALockIsHeldAsync(provider, connectionString,
                $@"INSERT INTO public.""StandaloneBulkWriteTestRows"" (""Value"") VALUES ({BlockedValue});",
                $"INSERT INTO [dbo].[StandaloneBulkWriteTestRows] ([Value]) VALUES ({BlockedValue});", holdFor, work);

        /// <summary>
        /// Runs <paramref name="work"/> while a second connection holds a lock on the keyed row <see cref="LockedKeyedRowId"/>: it
        /// updates that row in a transaction it holds open, and rolls back after <paramref name="holdFor"/>.
        /// </summary>
        static Task<Outcome> WhileAKeyedRowIsLockedAsync(string provider, string connectionString, TimeSpan holdFor, Func<Task<Outcome>> work) =>
            WhileALockIsHeldAsync(provider, connectionString,
                $@"UPDATE public.""StandaloneBulkWriteTestKeyedRows"" SET ""Value"" = -1 WHERE id = {LockedKeyedRowId};",
                $"UPDATE [dbo].[StandaloneBulkWriteTestKeyedRows] SET [Value] = -1 WHERE [id] = {LockedKeyedRowId};", holdFor, work);

        /// <summary>
        /// Runs <paramref name="work"/> while a second connection holds the advisory lock <see cref="AdvisoryLockKey"/> exclusively,
        /// in a transaction it holds open, so that every write to the domain table waits; it rolls back, which releases the lock,
        /// after <paramref name="holdFor"/>.
        /// </summary>
        static Task<Outcome> WhileTheAdvisoryLockIsHeldAsync(string connectionString, TimeSpan holdFor, Func<Task<Outcome>> work) =>
            WhileALockIsHeldAsync("PostgreSQL", connectionString, $"SELECT pg_advisory_xact_lock({AdvisoryLockKey});", null, holdFor, work);

        /// <summary>
        /// Runs <paramref name="work"/> inside the transaction retry policy with no unit of work, as the location services run their
        /// standalone bulk writes; on failure, records and logs the failure and rethrows. <paramref name="work"/> gets the attempt
        /// number. The test stops the policy after <paramref name="maxAttempts"/> attempts, and once <paramref name="testCancellationToken"/>
        /// - the test's own, cancelled when its time limit is up - is cancelled, no attempt starts its work: a test that timed out
        /// doesn't go on writing behind the tests after it.
        /// </summary>
        static async Task<Outcome> RunStandaloneAsync(Func<int, CancellationTokenSource, Task> work, CancellationToken testCancellationToken, int maxAttempts = MaxAttemptsBeforeTheTestStops)
        {
            var asyncRetryPolicyForDatabaseTransactions = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger);
            var exceptionHelper = new ExceptionHelper();
            var failures = new List<Exception>();
            var attempts = 0;
            Exception thrown = null;

            using (var cancellationTokenSource = new CancellationTokenSource())
            {
                try
                {
                    await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async pollyContext =>
                    {
                        attempts++;
                        if (attempts > maxAttempts)
                        {
                            throw new InvalidOperationException($"Stopped by the test after {maxAttempts} attempts.");
                        }
                        testCancellationToken.ThrowIfCancellationRequested();

                        try
                        {
                            await work(attempts, cancellationTokenSource);
                        }
                        catch (Exception ex)
                        {
                            failures.Add(ex);
                            exceptionHelper.LogException(ex, NLogLogLevelName.Error, $"Attempt {attempts} caught an exception");
                            throw;
                        }
                    }, new Context());
                }
                catch (Exception ex)
                {
                    thrown = ex;
                }
            }
            return new Outcome(attempts, failures, thrown);
        }

        static string Describe(Outcome outcome, CommandRetryCapture commandRetryCapture = null)
        {
            var description = $"Attempts: {outcome.Attempts}. Thrown: {outcome.Thrown?.GetType().Name}: {outcome.Thrown?.Message}. Failures: "
                + string.Join(" | ", outcome.Failures.Select(failure => string.Join(" -> ", UnitOfWork.ExceptionAndNestedExceptions(failure).Select(nested => $"{nested.GetType().Name}: {nested.Message}"))));
            if (commandRetryCapture != null)
            {
                var commandRetries = commandRetryCapture.CommandRetries;
                description += $" Command retries after a timeout: {commandRetries.Count}."
                    + string.Concat(commandRetries.Select(commandRetry => $" [{commandRetry.Split('\n')[0].Trim()}]"));
            }
            return description;
        }

        static bool AnyNestedMessageContains(Exception exception, string text) =>
            UnitOfWork.ExceptionAndNestedExceptions(exception).Any(nested => nested.Message.Contains(text, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// Whether the <paramref name="exception"/>, or one nested in it, is a primary key violation: SQL Server's ("Violation of
        /// PRIMARY KEY constraint"), or PostgreSQL's duplicate key (SQLSTATE 23505, "duplicate key value violates unique constraint").
        /// </summary>
        static bool IsPrimaryKeyViolation(Exception exception) =>
            UnitOfWork.ExceptionAndNestedExceptions(exception).Any(nested => nested is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            || AnyNestedMessageContains(exception, DatabaseResilienceHelper.PKViolationString)
            || AnyNestedMessageContains(exception, "duplicate key value");

        /// <summary>
        /// Asserts that the bulk write succeeded, and that the command wrap retried a step of it after a timeout: the first attempt
        /// was held up past the timeout, and a later one was given enough time.
        /// </summary>
        static void AssertSucceededAfterACommandRetry(Outcome outcome, CommandRetryCapture commandRetryCapture, string detail = "")
        {
            Assert.True(outcome.Thrown == null, $"{Describe(outcome, commandRetryCapture)}{detail}");
            Assert.True(commandRetryCapture.CommandRetries.Count >= 1, $"No command was retried after a timeout, so nothing was held up past the timeout. {Describe(outcome, commandRetryCapture)}{detail}");
        }

        /// <summary>
        /// A standalone bulk write whose first step on its destination table fails - the table doesn't exist - must not leave its
        /// connection open. For a delete or an update that step is the CREATE of the temporary table from the destination table
        /// (an update's drop of a leftover temporary table runs before it, and succeeds); for an insert it is the bulk copy, its
        /// only step. On PostgreSQL, after the failure, the pool of the standalone connections is cleared, which closes every
        /// connection that was given back to it; a connection never given back would keep its session. Within 10 seconds no
        /// session with the test's Application Name may be left. On SQL Server, whose sessions the test's login can't see, the
        /// standalone connections' pool holds one connection, and after the failure it has to give a connection within 5
        /// seconds: it can't while the bulk write's connection was never given back. That check can miss a leak: a connection
        /// that was never closed, once garbage-collected, can be reclaimed by SqlClient's pool, which can then give a connection
        /// again. Every attempt of a standalone bulk write has to close its connection, whether it succeeds or fails.
        /// </summary>
        [Theory(Timeout = QuickTestTimeoutMilliseconds)]
        [InlineData("PostgreSQL", Common.DatabaseWriteOperationType.Update)]
        [InlineData("PostgreSQL", Common.DatabaseWriteOperationType.Delete)]
        [InlineData("PostgreSQL", Common.DatabaseWriteOperationType.Insert)]
        [InlineData("SQLServer", Common.DatabaseWriteOperationType.Update)]
        [InlineData("SQLServer", Common.DatabaseWriteOperationType.Delete)]
        [InlineData("SQLServer", Common.DatabaseWriteOperationType.Insert)]
        public async Task AStandaloneBulkWriteWhoseFirstStepFails_LeavesNoConnectionOpen(string provider, Common.DatabaseWriteOperationType writeOperationType)
        {
            var connectionString = ConnectionStringForTest(provider);
            await DropMissingTableAsync(provider, connectionString);
            if (provider == "PostgreSQL")
            {
                await AssertOtherSessionsAreVisibleAsync(provider, connectionString);
            }
            var applicationName = UniqueApplicationName();
            var standaloneConnectionString = provider == "PostgreSQL"
                ? StandaloneConnectionString(provider, connectionString, applicationName)
                : StandaloneConnectionString(provider, connectionString, applicationName, maxPoolSize: 1, connectTimeoutSeconds: 5);
            var context = CreateContext(provider, standaloneConnectionString);
            var persister = new GenericEntityPersister<DbStandaloneBulkWriteTestMissingRow>(new EntityPersistenceLogger());
            var rows = Enumerable.Range(1, 10)
                .Select(id => new DbStandaloneBulkWriteTestMissingRow { id = id, Value = id, DatabaseWriteOperationType = writeOperationType })
                .ToList();

            var outcome = await RunStandaloneAsync(async (attempt, cancellationTokenSource) =>
                await persister.PersistEntitiesToDatabaseAsync(context, rows, cancellationTokenSource, Logging.LogLevel.Debug, true, useStandaloneDbConnection: true), TestContext.Current.CancellationToken);

            Assert.True(outcome.Thrown != null && AnyNestedMessageContains(outcome.Thrown, DbStandaloneBulkWriteTestMissingRow.TableName), $"The bulk write didn't fail on its missing table. {Describe(outcome)}");
            if (provider == "PostgreSQL")
            {
                ClearPool(provider, standaloneConnectionString);
                var sessionsLeft = await WaitForSessionsToEndAsync(provider, connectionString, applicationName);
                Assert.True(sessionsLeft == 0, $"{sessionsLeft} standalone connection session(s) still open {SessionsEndWithin.TotalSeconds} seconds after the pool was cleared. {Describe(outcome)}");
            }
            else
            {
                var (opened, failure) = await SqlServerPoolGivesAConnectionAsync(standaloneConnectionString);
                ClearPool(provider, standaloneConnectionString);
                Assert.True(opened, $"The standalone connections' pool, which holds one connection, gave none within 5 seconds, so the bulk write's connection was never given back: {failure} {Describe(outcome)}");
            }
        }

        /// <summary>
        /// A standalone bulk update, on PostgreSQL, whose COPY into its temporary table is held up for 30 seconds - by the domain
        /// table's CHECK, waiting for an advisory lock that a second connection holds - longer than the 3-second timeout. A COPY
        /// that times out breaks its connection, so the retry has to run on a connection of its own, and with a longer timeout,
        /// and the whole sequence - the temporary table lives in the broken session - has to run again. It has to succeed, after
        /// a command retry, and afterwards every row has its new value.
        /// <para>
        /// The domain's CHECK holds up the UPDATE step too, so a command retry alone doesn't show that the COPY was what timed out.
        /// While the test runs, its sessions are sampled: a COPY has to be seen waiting for the advisory lock, and at least two
        /// sessions have to be seen - the COPY that timed out broke its connection, and its session waits on the server until the
        /// lock is released, so a retry can only run in another one.
        /// </para>
        /// </summary>
        [Fact(Timeout = HeldUpTestTimeoutMilliseconds)]
        public async Task PostgreSQL_AStandaloneBulkUpdateWhoseCopyTimesOut_SucceedsOnALaterAttempt()
        {
            const string provider = "PostgreSQL";
            var connectionString = ConnectionStringForTest(provider);
            await AssertOtherSessionsAreVisibleAsync(provider, connectionString);
            var applicationName = UniqueApplicationName();
            var standaloneConnectionString = StandaloneConnectionString(provider, connectionString, applicationName);
            await CreateDomainTableAsync(connectionString);
            try
            {
                var context = CreateContext(provider, standaloneConnectionString);
                var persister = new GenericEntityPersister<DbStandaloneBulkWriteTestDomainRow>(new EntityPersistenceLogger());
                var rows = Enumerable.Range(1, KeyedRowCount)
                    .Select(id => new DbStandaloneBulkWriteTestDomainRow { id = id, Value = id, DatabaseWriteOperationType = Common.DatabaseWriteOperationType.Update })
                    .ToList();

                using var commandRetryCapture = new CommandRetryCapture();
                var (outcome, sessionSamples) = await WhileSamplingSessionsAsync(provider, connectionString, applicationName, () =>
                    WhileTheAdvisoryLockIsHeldAsync(connectionString, TimeSpan.FromSeconds(30), () =>
                        RunStandaloneAsync(async (attempt, cancellationTokenSource) =>
                            await persister.PersistEntitiesToDatabaseAsync(context, rows, cancellationTokenSource, Logging.LogLevel.Debug, true, useStandaloneDbConnection: true), TestContext.Current.CancellationToken)));
                var sessionsText = DescribeSessions(sessionSamples);

                AssertSucceededAfterACommandRetry(outcome, commandRetryCapture, sessionsText);
                Assert.True(sessionSamples.Any(sample => sample.IsWaitingForALockIn("COPY", advisoryOnly: true)), $"No COPY was seen waiting for the advisory lock, so the COPY may not be what timed out. {Describe(outcome, commandRetryCapture)}{sessionsText}");
                Assert.True(DistinctSessionCount(sessionSamples) >= 2, $"The attempts ran in fewer than two sessions, so no retry ran in a session other than the one whose COPY timed out. {Describe(outcome, commandRetryCapture)}{sessionsText}");
                Assert.Equal(Enumerable.Range(1, KeyedRowCount).Select(id => (long)id), await ReadDomainValuesAsync(connectionString));
            }
            finally
            {
                // A session that a timeout broke can still be running its statement on the server; let it end before the drop.
                ClearPool(provider, standaloneConnectionString);
                await WaitForSessionsToEndAsync(provider, connectionString, applicationName);
                await DropDomainTableAsync(connectionString);
            }
        }

        /// <summary>
        /// A standalone bulk insert of 15,000 rows while a second connection holds a lock on one key it has to insert, for 30
        /// seconds: longer than the 3-second timeout. On SQL Server the key is in the second 10,000-row batch. A later attempt has
        /// to be given enough time to wait for the lock, and succeed, after a command retry. A failed attempt must leave nothing
        /// committed - not SQL Server's first batch, nor a PostgreSQL COPY that the timeout left running on the server - so no
        /// attempt runs into a primary key violation, and afterwards every row is there, once. Before the rows are read on
        /// PostgreSQL, the test's sessions are let end, so that a COPY still running on the server has finished.
        /// </summary>
        [Theory(Timeout = HeldUpTestTimeoutMilliseconds)]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task AStandaloneBulkInsertHeldUpLongerThanTheTimeout_SucceedsOnALaterAttempt_WithoutSendingRowsTwice(string provider)
        {
            var connectionString = ConnectionStringForTest(provider);
            var applicationName = UniqueApplicationName();
            var standaloneConnectionString = StandaloneConnectionString(provider, connectionString, applicationName);
            await CreateTableAsync(provider, connectionString);
            try
            {
                var context = CreateContext(provider, standaloneConnectionString);
                var persister = new GenericEntityPersister<DbStandaloneBulkWriteTestRow>(new EntityPersistenceLogger());
                var rows = Enumerable.Range(1, BulkRowCount)
                    .Select(value => new DbStandaloneBulkWriteTestRow { Value = value, DatabaseWriteOperationType = Common.DatabaseWriteOperationType.Insert })
                    .ToList();

                using var commandRetryCapture = new CommandRetryCapture();
                var outcome = await WhileARowLockIsHeldAsync(provider, connectionString, TimeSpan.FromSeconds(30), () =>
                    RunStandaloneAsync(async (attempt, cancellationTokenSource) =>
                        await persister.PersistEntitiesToDatabaseAsync(context, rows, cancellationTokenSource, Logging.LogLevel.Debug, true, useStandaloneDbConnection: true), TestContext.Current.CancellationToken));

                ClearPool(provider, standaloneConnectionString);
                var sessionsLeftText = "";
                if (provider == "PostgreSQL")
                {
                    sessionsLeftText = $"; {await WaitForSessionsToEndAsync(provider, connectionString, applicationName)} standalone session(s) left";
                }
                var values = await ReadValuesAsync(provider, connectionString);
                var detail = $" Afterwards: {values.Length} row(s), {values.Distinct().Count()} distinct{sessionsLeftText}.";

                AssertSucceededAfterACommandRetry(outcome, commandRetryCapture, detail);
                Assert.All(outcome.Failures, failure => Assert.False(IsPrimaryKeyViolation(failure), $"{Describe(outcome, commandRetryCapture)}{detail}"));
                Assert.Equal(Enumerable.Range(1, BulkRowCount).Select(value => (long)value), values);
            }
            finally
            {
                await DropTableAsync(provider, connectionString);
            }
        }

        /// <summary>
        /// A standalone bulk update of 1,000 rows whose UPDATE step - not its copy into the temporary table - is held up by a lock
        /// that a second connection holds on one of the rows for 30 seconds, longer than the 3-second timeout. The standalone
        /// connections' pool holds one connection, so a retry on a new connection gets the same session as the attempt before
        /// it; on PostgreSQL the pool doesn't reset a connection given back to it, so that session keeps any temporary table that
        /// the attempt before it left. A later attempt has to be given enough time to wait for the lock, and succeed, after a command retry, without
        /// running into the temporary table of an attempt before it ("already exists"). Afterwards every row has its new value.
        /// <para>
        /// On PostgreSQL the test's sessions are sampled while it runs, and exactly one session - one backend process id and
        /// start time - has to be seen: so every attempt ran in the session that kept the temporary table of the attempt before
        /// it, and the drop of a leftover temporary table at the start of an attempt is what let the retry succeed. (If the
        /// timed-out UPDATE broke its connection instead of being cancelled, the retry would run in a new session, and the test
        /// fails rather than pass without testing that drop.) On SQL Server the test can't show which session an attempt ran
        /// in: SqlClient resets a pooled session before it is reused, which drops its temporary tables, and the test's login
        /// can't see the sessions. There it shows only that the retry succeeds.
        /// </para>
        /// </summary>
        [Theory(Timeout = HeldUpTestTimeoutMilliseconds)]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task AStandaloneBulkUpdateWhoseUpdateIsHeldUp_SucceedsOnALaterAttempt_OnTheSameSession(string provider)
        {
            var connectionString = ConnectionStringForTest(provider);
            if (provider == "PostgreSQL")
            {
                await AssertOtherSessionsAreVisibleAsync(provider, connectionString);
            }
            var applicationName = UniqueApplicationName();
            var standaloneConnectionString = StandaloneConnectionString(provider, connectionString, applicationName, maxPoolSize: 1, noResetOnClose: true);
            await CreateKeyedTableAsync(provider, connectionString);
            try
            {
                var context = CreateContext(provider, standaloneConnectionString);
                var persister = new GenericEntityPersister<DbStandaloneBulkWriteTestKeyedRow>(new EntityPersistenceLogger());
                var rows = Enumerable.Range(1, KeyedRowCount)
                    .Select(id => new DbStandaloneBulkWriteTestKeyedRow { id = id, Value = id, DatabaseWriteOperationType = Common.DatabaseWriteOperationType.Update })
                    .ToList();

                using var commandRetryCapture = new CommandRetryCapture();
                var (outcome, sessionSamples) = await WhileSamplingSessionsAsync(provider, connectionString, applicationName, () =>
                    WhileAKeyedRowIsLockedAsync(provider, connectionString, TimeSpan.FromSeconds(30), () =>
                        RunStandaloneAsync(async (attempt, cancellationTokenSource) =>
                            await persister.PersistEntitiesToDatabaseAsync(context, rows, cancellationTokenSource, Logging.LogLevel.Debug, true, useStandaloneDbConnection: true), TestContext.Current.CancellationToken)));
                var sessionsText = sessionSamples == null ? "" : DescribeSessions(sessionSamples);

                AssertSucceededAfterACommandRetry(outcome, commandRetryCapture, sessionsText);
                Assert.All(outcome.Failures, failure => Assert.False(AnyNestedMessageContains(failure, "already exists"), $"{Describe(outcome, commandRetryCapture)}{sessionsText}"));
                if (sessionSamples != null)
                {
                    Assert.True(DistinctSessionCount(sessionSamples) == 1, $"The attempts ran in {DistinctSessionCount(sessionSamples)} sessions, not 1, so the retry didn't run in the session that kept the temporary table of the attempt before it. {Describe(outcome, commandRetryCapture)}{sessionsText}");
                }
                Assert.Equal(Enumerable.Range(1, KeyedRowCount).Select(id => (long)id), await ReadKeyedValuesAsync(provider, connectionString));
            }
            finally
            {
                ClearPool(provider, standaloneConnectionString);
                if (provider == "PostgreSQL")
                {
                    await WaitForSessionsToEndAsync(provider, connectionString, applicationName);
                }
                await DropKeyedTableAsync(provider, connectionString);
            }
        }

        /// <summary>
        /// A standalone bulk delete of all 1,000 rows of the keyed table whose DELETE step is held up by a lock that a second
        /// connection holds on one of the rows for 30 seconds, longer than the 3-second timeout. A later attempt has to be given
        /// enough time to wait for the lock, and succeed, after a command retry, and afterwards the table is empty. On PostgreSQL
        /// the test's sessions are sampled while it runs, and a DELETE has to be seen waiting for a lock, so that the DELETE is
        /// known to be what timed out; on SQL Server, whose sessions the test's login can't see, the DELETE is the only step that
        /// touches the locked row.
        /// <para>
        /// Each attempt of a standalone bulk delete runs its steps in a transaction of its own: the attempt that times out rolls
        /// it back, and the one that succeeds commits it, so this test runs both. It can't show that the transaction is needed:
        /// a delete without it passes too, because no step of a bulk delete can honestly be made to fail after a step before it
        /// has committed - a timed-out DELETE is rolled back by the server, and the temporary table goes with its session.
        /// </para>
        /// </summary>
        [Theory(Timeout = HeldUpTestTimeoutMilliseconds)]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task AStandaloneBulkDeleteWhoseDeleteIsHeldUp_SucceedsOnALaterAttempt(string provider)
        {
            var connectionString = ConnectionStringForTest(provider);
            if (provider == "PostgreSQL")
            {
                await AssertOtherSessionsAreVisibleAsync(provider, connectionString);
            }
            var applicationName = UniqueApplicationName();
            var standaloneConnectionString = StandaloneConnectionString(provider, connectionString, applicationName);
            await CreateKeyedTableAsync(provider, connectionString);
            try
            {
                var context = CreateContext(provider, standaloneConnectionString);
                var persister = new GenericEntityPersister<DbStandaloneBulkWriteTestKeyedRow>(new EntityPersistenceLogger());
                var rows = Enumerable.Range(1, KeyedRowCount)
                    .Select(id => new DbStandaloneBulkWriteTestKeyedRow { id = id, DatabaseWriteOperationType = Common.DatabaseWriteOperationType.Delete })
                    .ToList();

                using var commandRetryCapture = new CommandRetryCapture();
                var (outcome, sessionSamples) = await WhileSamplingSessionsAsync(provider, connectionString, applicationName, () =>
                    WhileAKeyedRowIsLockedAsync(provider, connectionString, TimeSpan.FromSeconds(30), () =>
                        RunStandaloneAsync(async (attempt, cancellationTokenSource) =>
                            await persister.PersistEntitiesToDatabaseAsync(context, rows, cancellationTokenSource, Logging.LogLevel.Debug, true, useStandaloneDbConnection: true), TestContext.Current.CancellationToken)));
                var sessionsText = sessionSamples == null ? "" : DescribeSessions(sessionSamples);
                var values = await ReadKeyedValuesAsync(provider, connectionString);
                var detail = $" Afterwards: {values.Length} row(s).{sessionsText}";

                AssertSucceededAfterACommandRetry(outcome, commandRetryCapture, detail);
                if (sessionSamples != null)
                {
                    Assert.True(sessionSamples.Any(sample => sample.IsWaitingForALockIn("DELETE")), $"No DELETE was seen waiting for a lock, so the DELETE may not be what timed out. {Describe(outcome, commandRetryCapture)}{detail}");
                }
                Assert.True(values.Length == 0, $"The table still has rows after the bulk delete. {Describe(outcome, commandRetryCapture)}{detail}");
            }
            finally
            {
                ClearPool(provider, standaloneConnectionString);
                if (provider == "PostgreSQL")
                {
                    await WaitForSessionsToEndAsync(provider, connectionString, applicationName);
                }
                await DropKeyedTableAsync(provider, connectionString);
            }
        }
    }
}
