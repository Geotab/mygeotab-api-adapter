using Dapper;
using Microsoft.Data.SqlClient;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Coordination;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using MyGeotabAPIAdapter.Database.DataAccess;
using NLog;
using Npgsql;
using System.Data.Common;
using System.Globalization;
using System.Runtime.ExceptionServices;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql
{
    /// <summary>
    /// What a read took: its rows, and the attempts its statements needed.
    /// </summary>
    /// <param name="Rows">The rows passed on.</param>
    /// <param name="Attempts">The statements run, each retry counted.</param>
    /// <param name="Resumes">The timeouts after rows, read on after the last row.</param>
    /// <param name="Splits">The timeouts before any row, split in two.</param>
    public sealed record RowReadSummary(long Rows, int Attempts, int Resumes, int Splits);

    /// <summary>
    /// The limits a read of the adapter's tables keeps to.
    /// </summary>
    /// <param name="StatementTimeoutSeconds">How long one statement may run before it's resumed or split.</param>
    public sealed record AdapterReadLimits(int StatementTimeoutSeconds)
    {
        /// <summary>
        /// Five minutes a statement.
        /// </summary>
        public static AdapterReadLimits Default { get; } = new(300);
    }

    /// <summary>
    /// Reads bounded statements of the adapter's tables, row by row.
    /// </summary>
    public interface IAdapterRowReader
    {
        /// <summary>
        /// Passes the statement's rows to <paramref name="onRow"/> once each, in the statement's order, with each row's
        /// order key. A statement that times out after returning rows reads on after the last one; one that times out
        /// before any row is split, and its halves read one after the other; one too narrow to split fails with its
        /// timeout, a database error.
        /// </summary>
        /// <param name="statement">The statement.</param>
        /// <param name="onRow">Called with the reader on each row, which it may read but not advance.</param>
        /// <param name="cancellationToken">The token.</param>
        Task<RowReadSummary> ReadAsync(ReadStatement statement, Action<DbDataReader, OrderKey> onRow, CancellationToken cancellationToken);

        /// <summary>
        /// Counts a location table's rows by stamp: those a location statement over the same keys and stamps returns. A
        /// count that times out is split by key, and its halves counted one after the other; one too narrow to split
        /// fails with its timeout, a database error.
        /// </summary>
        /// <param name="count">The count.</param>
        /// <param name="cancellationToken">The token.</param>
        /// <returns>Each stamp's rows; a stamp no row carries is missing.</returns>
        Task<IReadOnlyDictionary<DateTime, long>> CountAsync(LocationCountStatement count, CancellationToken cancellationToken);
    }

    /// <summary>
    /// One attempt at a statement: the rows it passed on, the last one's order key, and its timeout, if it timed out.
    /// </summary>
    internal sealed record ReadAttempt(long Rows, OrderKey? LastRead, ExceptionDispatchInfo? Timeout);

    /// <summary>
    /// One attempt at a count: each stamp's rows, or its timeout, if it timed out.
    /// </summary>
    internal sealed record CountAttempt(IReadOnlyDictionary<DateTime, long>? Rows, ExceptionDispatchInfo? Timeout);

    /// <summary>
    /// Reads the adapter's tables for the publisher's streams. Each attempt at a statement enters the read gate, opens a
    /// connection of its own, which it gives the gate, and runs in a READ COMMITTED transaction with the lock timeout and
    /// the statement timeout: PostgreSQL's <c>statement_timeout</c>, with the client's command timeout a little longer as a
    /// backstop, and SQL Server's command timeout. SQL Server's reads also yield in a deadlock, and PostgreSQL checks during
    /// a statement that the publisher is still connected, where the server can. Rows stream through to the caller, never
    /// buffered.
    /// <para>
    /// A cancelled read, by the gate's close or the caller, fails as cancelled whatever the driver threw: PostgreSQL
    /// reports a cancelled statement with the code a statement timeout has, and only a read whose token is still live has
    /// timed out.
    /// </para>
    /// </summary>
    public sealed class AdapterRowReader : IAdapterRowReader
    {
        /// <summary>
        /// How often PostgreSQL 14 and later checks, during a statement, that the publisher is still connected, in seconds.
        /// </summary>
        public const int ClientConnectionCheckSeconds = 10;

        /// <summary>
        /// How much longer than the server's statement timeout PostgreSQL's client waits, as a backstop, in seconds.
        /// </summary>
        public const int PostgreSqlClientBackstopSeconds = 10;

        static readonly Logger logger = LogManager.GetCurrentClassLogger();
        readonly IDatabaseUnitOfWorkContext context;
        readonly ReadGate gate;
        readonly AdapterReadLimits limits;

        /// <summary>
        /// Initializes a new instance of the <see cref="AdapterRowReader"/> class.
        /// </summary>
        public AdapterRowReader(IDatabaseUnitOfWorkContext context, ReadGate gate, AdapterReadLimits limits)
        {
            ArgumentNullException.ThrowIfNull(context);
            ArgumentNullException.ThrowIfNull(gate);
            ArgumentNullException.ThrowIfNull(limits);
            if (limits.StatementTimeoutSeconds <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(limits), limits.StatementTimeoutSeconds, "A statement timeout is at least a second.");
            }
            this.context = context;
            this.gate = gate;
            this.limits = limits;
        }

        /// <summary>
        /// Runs before each attempt, with its number from 1: for the tests, which hold a lock and release it.
        /// </summary>
        internal Func<int, CancellationToken, Task>? BeforeAttemptForTests { get; init; }

        /// <inheritdoc/>
        public Task<RowReadSummary> ReadAsync(ReadStatement statement, Action<DbDataReader, OrderKey> onRow, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(statement);
            ArgumentNullException.ThrowIfNull(onRow);
            return ReadStatementsAsync(statement, onRow, AttemptAsync, UuidOrder.For(context.ProviderType), cancellationToken);
        }

        /// <summary>
        /// Reads the statement through <paramref name="attempt"/>, resuming or splitting it after each timeout, until
        /// every row is passed on. A split keeps <paramref name="uuidOrder"/>, the engine's.
        /// </summary>
        internal static async Task<RowReadSummary> ReadStatementsAsync(
            ReadStatement statement,
            Action<DbDataReader, OrderKey> onRow,
            Func<ReadStatement, int, Action<DbDataReader, OrderKey>, CancellationToken, Task<ReadAttempt>> attempt,
            IComparer<Guid> uuidOrder,
            CancellationToken cancellationToken)
        {
            // The halves of a split go on the stack second first, so the first is read first and the rows keep the
            // statement's order.
            var pending = new Stack<ReadStatement>();
            pending.Push(statement);
            long rows = 0;
            var attempts = 0;
            var resumes = 0;
            var splits = 0;
            while (pending.TryPop(out var current))
            {
                cancellationToken.ThrowIfCancellationRequested();
                attempts++;
                var result = await attempt(current, attempts, onRow, cancellationToken);
                rows += result.Rows;
                if (result.Timeout == null)
                {
                    continue;
                }
                var table = current.Table.TableName;
                if (result.LastRead is OrderKey lastRead)
                {
                    var resumed = StatementSplitter.ResumeAfter(current, lastRead, result.Rows);
                    if (resumed.Limit == 0)
                    {
                        // A page that timed out while its last row streamed has all it asked for.
                        continue;
                    }
                    resumes++;
                    logger.Warn($"A read of {table} timed out after {result.Rows.ToString(CultureInfo.InvariantCulture)} row(s); reading on after the last one, {lastRead}.");
                    pending.Push(resumed);
                }
                else if (StatementSplitter.Split(current, uuidOrder) is (ReadStatement first, ReadStatement second))
                {
                    splits++;
                    logger.Warn($"A read of {table} timed out before returning a row; splitting it in two.");
                    pending.Push(second);
                    pending.Push(first);
                }
                else
                {
                    logger.Warn($"A read of {table} timed out before returning a row, and covers too little to split.");
                    result.Timeout.Throw();
                }
            }
            return new RowReadSummary(rows, attempts, resumes, splits);
        }

        /// <inheritdoc/>
        public Task<IReadOnlyDictionary<DateTime, long>> CountAsync(LocationCountStatement count, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(count);
            return CountStatementsAsync(count, CountAttemptAsync, cancellationToken);
        }

        /// <summary>
        /// Counts through <paramref name="attempt"/>, splitting the count by key after each timeout, and adds up the
        /// counts of its pieces.
        /// </summary>
        internal static async Task<IReadOnlyDictionary<DateTime, long>> CountStatementsAsync(
            LocationCountStatement count,
            Func<LocationCountStatement, CancellationToken, Task<CountAttempt>> attempt,
            CancellationToken cancellationToken)
        {
            var pending = new Stack<LocationCountStatement>();
            pending.Push(count);
            var totals = new Dictionary<DateTime, long>();
            while (pending.TryPop(out var current))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var result = await attempt(current, cancellationToken);
                if (result.Timeout == null)
                {
                    foreach (var (stamp, rows) in result.Rows!)
                    {
                        totals[stamp] = totals.GetValueOrDefault(stamp) + rows;
                    }
                    continue;
                }
                var table = current.Table.TableName;
                if (StatementSplitter.SplitKeys(current.Keys) is (KeyRange first, KeyRange second))
                {
                    logger.Warn($"A count of {table} timed out; splitting it in two.");
                    pending.Push(current with { Keys = second });
                    pending.Push(current with { Keys = first });
                }
                else
                {
                    logger.Warn($"A count of {table} timed out, and covers too little to split.");
                    result.Timeout.Throw();
                }
            }
            return totals;
        }

        async Task<CountAttempt> CountAttemptAsync(LocationCountStatement count, CancellationToken cancellationToken)
        {
            var command = AdapterReadSql.BuildCount(count, context.ProviderType);
            using var gated = await gate.EnterAsync(cancellationToken);
            try
            {
                await using var connection = await PublisherConnections.OpenAsync(context);
                gated.AttachConnection(connection);
                await using var transaction = await PublisherConnections.BeginWithLockTimeoutAsync(connection, context.ProviderType, gated.Token);
                await connection.ExecuteAsync(new CommandDefinition(GetSessionLimitsSql(), null, transaction, cancellationToken: gated.Token));
                var rows = new Dictionary<DateTime, long>();
                try
                {
                    await using var reader = await connection.ExecuteReaderAsync(new CommandDefinition(command.Text, command.Parameters, transaction, CommandTimeoutSeconds, cancellationToken: gated.Token));
                    while (await reader.ReadAsync(gated.Token))
                    {
                        rows.Add(DbParameters.AsUtc(reader.GetDateTime(0)), reader.GetInt64(1));
                    }
                }
                catch (Exception exception) when (gated.Token.IsCancellationRequested == false && IsStatementTimeout(exception, context.ProviderType))
                {
                    return new CountAttempt(null, ExceptionDispatchInfo.Capture(exception));
                }
                await transaction.CommitAsync(gated.Token);
                return new CountAttempt(rows, null);
            }
            catch (Exception exception) when (exception is not OperationCanceledException && gated.Token.IsCancellationRequested)
            {
                throw new OperationCanceledException($"A count of {count.Table.TableName} was cancelled.", exception, gated.Token);
            }
        }

        async Task<ReadAttempt> AttemptAsync(ReadStatement statement, int number, Action<DbDataReader, OrderKey> onRow, CancellationToken cancellationToken)
        {
            if (BeforeAttemptForTests is { } beforeAttempt)
            {
                await beforeAttempt(number, cancellationToken);
            }
            var command = AdapterReadSql.Build(statement, context.ProviderType);
            using var gated = await gate.EnterAsync(cancellationToken);
            long rows = 0;
            OrderKey? lastRead = null;
            try
            {
                await using var connection = await PublisherConnections.OpenAsync(context);
                gated.AttachConnection(connection);
                await using var transaction = await PublisherConnections.BeginWithLockTimeoutAsync(connection, context.ProviderType, gated.Token);
                await connection.ExecuteAsync(new CommandDefinition(GetSessionLimitsSql(), null, transaction, cancellationToken: gated.Token));
                try
                {
                    await using var reader = await connection.ExecuteReaderAsync(new CommandDefinition(command.Text, command.Parameters, transaction, CommandTimeoutSeconds, cancellationToken: gated.Token));
                    var orderColumns = GetOrderColumns(statement, reader);
                    while (await reader.ReadAsync(gated.Token))
                    {
                        var orderKey = ReadOrderKey(reader, orderColumns);
                        try
                        {
                            onRow(reader, orderKey);
                        }
                        catch (Exception exception)
                        {
                            throw new RowConsumerException(exception);
                        }
                        rows++;
                        lastRead = orderKey;
                    }
                }
                catch (Exception exception) when (exception is not RowConsumerException && gated.Token.IsCancellationRequested == false && IsStatementTimeout(exception, context.ProviderType))
                {
                    return new ReadAttempt(rows, lastRead, ExceptionDispatchInfo.Capture(exception));
                }
                await transaction.CommitAsync(gated.Token);
                return new ReadAttempt(rows, lastRead, null);
            }
            catch (RowConsumerException consumer)
            {
                ExceptionDispatchInfo.Capture(consumer.InnerException!).Throw();
                throw;
            }
            catch (Exception exception) when (exception is not OperationCanceledException && gated.Token.IsCancellationRequested)
            {
                throw new OperationCanceledException($"A read of {statement.Table.TableName} was cancelled.", exception, gated.Token);
            }
        }

        int CommandTimeoutSeconds => context.ProviderType == DataAccessProviderType.PostgreSQL
            ? limits.StatementTimeoutSeconds + PostgreSqlClientBackstopSeconds
            : limits.StatementTimeoutSeconds;

        string GetSessionLimitsSql()
        {
            var timeout = limits.StatementTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
            var check = ClientConnectionCheckSeconds.ToString(CultureInfo.InvariantCulture);
            return context.ProviderType switch
            {
                // The connection check only where the server has the setting (14 and later) and its platform can tell a
                // client has gone (Linux, not Windows); elsewhere the statement timeout alone ends a statement the
                // publisher left behind. The block's handler keeps a refusal from aborting the read's transaction.
                DataAccessProviderType.PostgreSQL => $"SET LOCAL statement_timeout = '{timeout}s'; " +
                    $"DO $$ BEGIN PERFORM pg_catalog.set_config('client_connection_check_interval', '{check}s', true); EXCEPTION WHEN invalid_parameter_value OR undefined_object THEN NULL; END $$;",
                // For the session, which the connection pool resets when the connection is reused.
                DataAccessProviderType.SQLServer => "SET DEADLOCK_PRIORITY LOW;",
                _ => throw new NotSupportedException($"The '{context.ProviderType}' DataAccessProviderType is not supported.")
            };
        }

        /// <summary>
        /// Whether the failure is the statement's timeout: PostgreSQL's 57014 or its client's timeout, SQL Server's -2.
        /// A lock timeout (55P03; 1222) isn't: it's a database error, retried after a back-off. PostgreSQL's 57014 is also
        /// what a cancelled statement reports, so the caller asks only while the read's token is live.
        /// </summary>
        internal static bool IsStatementTimeout(Exception exception, DataAccessProviderType providerType)
        {
            for (Exception? current = exception; current != null; current = current.InnerException)
            {
                var timedOut = providerType switch
                {
                    DataAccessProviderType.PostgreSQL => current is PostgresException { SqlState: PostgresErrorCodes.QueryCanceled } || current is NpgsqlException { InnerException: TimeoutException },
                    DataAccessProviderType.SQLServer => current is SqlException { Number: -2 },
                    _ => false,
                };
                if (timedOut)
                {
                    return true;
                }
            }
            return false;
        }

        static (int Ordinal, ParquetType Type)[] GetOrderColumns(ReadStatement statement, DbDataReader reader)
        {
            return statement.OrderColumns.Select(name =>
            {
                var column = statement.Table.Columns.FirstOrDefault(candidate => string.Equals(candidate.Name, name, StringComparison.Ordinal))
                    ?? throw new InvalidOperationException($"{statement.Table.TableName}'s order column {name} isn't declared.");
                return (reader.GetOrdinal(name), column.Type);
            }).ToArray();
        }

        static OrderKey ReadOrderKey(DbDataReader reader, (int Ordinal, ParquetType Type)[] orderColumns)
        {
            var values = new object[orderColumns.Length];
            for (var index = 0; index < orderColumns.Length; index++)
            {
                var (ordinal, type) = orderColumns[index];
                values[index] = type switch
                {
                    ParquetType.Timestamp => DbParameters.AsUtc(reader.GetDateTime(ordinal)),
                    ParquetType.Int64 => reader.GetInt64(ordinal),
                    // A narrower integer, such as the smallint ids of the tables exported whole, is held as a long.
                    ParquetType.Int32 or ParquetType.Int16 => Convert.ToInt64(reader.GetValue(ordinal), CultureInfo.InvariantCulture),
                    ParquetType.Uuid => reader.GetGuid(ordinal),
                    _ => throw new InvalidOperationException($"An order column of type {type} isn't a time, a long or a uuid."),
                };
            }
            return new OrderKey(values);
        }

        // The caller's failure on a row, kept apart from the database's, so it's never taken for a timeout or a cancel.
        sealed class RowConsumerException(Exception inner) : Exception(inner.Message, inner);
    }
}
