using Dapper.Contrib.Extensions;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The columns of the rows that the GetAllAsync tests read: a key, a column to sort on, and a change-tracking
    /// timestamp. No table holds them; the tests' connections record each statement instead of running it.
    /// </summary>
    public abstract class GetAllAsyncTestRow
    {
        [Key]
        public long id { get; set; }
        public string GeotabId { get; set; }
        [ChangeTracker]
        public DateTime RecordLastChangedUtc { get; set; }
    }

    /// <summary>
    /// Tests that <see cref="SqlMapperExtensions.GetAllAsync{T}"/> runs, on every call, the SQL for that call's own
    /// arguments. It used to build its SQL on the first call for an entity type and reuse it for the life of the process,
    /// so a later call's changedSince, results limit and sort column were ignored. The database caches' first call is
    /// their initial load, so every later "changed since" refresh reran the initial load's query, which reads in effect
    /// the whole table.
    /// </summary>
    /// <typeparam name="TConnection">The recording connection, which sets the SQL dialect.</typeparam>
    public abstract class SqlMapperExtensionsGetAllAsyncTests<TConnection> where TConnection : RecordingDbConnection, new()
    {
        static readonly DateTime InitialLoadChangedSince = new(1912, 6, 23, 0, 0, 0, DateTimeKind.Utc);
        static readonly DateTime LaterRefreshChangedSince = new(2026, 10, 13, 12, 34, 56, DateTimeKind.Utc);

        // Each test reads its own row type, and as these are nested in a generic class, so does each dialect. No test can
        // then be handed SQL that another one caused to be built.
        public class ChangedSinceRow : GetAllAsyncTestRow { }
        public class ResultsLimitRow : GetAllAsyncTestRow { }
        public class SortColumnRow : GetAllAsyncTestRow { }
        public class NoChangedSinceRow : GetAllAsyncTestRow { }

        sealed record GetAllAsyncCall(int? ResultsLimit = null, DateTime? ChangedSince = null, string SortColumnName = "");

        /// <summary>
        /// Makes each of the <paramref name="calls"/> on one connection and returns the statements it ran, one per call.
        /// </summary>
        static async Task<List<string>> RunAsync<TRow>(params GetAllAsyncCall[] calls) where TRow : class
        {
            var connection = new TConnection();
            foreach (var call in calls)
            {
                await connection.GetAllAsync<TRow>(null, null, call.ResultsLimit, call.ChangedSince, call.SortColumnName);
            }
            Assert.Equal(calls.Length, connection.ExecutedSql.Count);
            return connection.ExecutedSql;
        }

        /// <summary>
        /// The statement that <see cref="SqlMapperSqlBuilder.GetSqlForGetAllAsync"/> builds for a <typeparamref name="TRow"/>
        /// call with these arguments, in this class's dialect.
        /// </summary>
        static string ExpectedSql<TRow>(string sortColumnName, int? resultsLimit = null, DateTime? changedSince = null) =>
            SqlMapperSqlBuilder.GetSqlForGetAllAsync($"{typeof(TRow).Name}s", sortColumnName,
                changedSince == null ? null : nameof(GetAllAsyncTestRow.RecordLastChangedUtc), typeof(TConnection).Namespace, resultsLimit, changedSince);

        /// <summary>
        /// A refresh asks for the rows changed since its own time, not since the first call's.
        /// </summary>
        [Fact]
        public async Task ACallWithALaterChangedSince_RunsItsOwnStatement()
        {
            var executedSql = await RunAsync<ChangedSinceRow>(new(ChangedSince: InitialLoadChangedSince), new(ChangedSince: LaterRefreshChangedSince));

            Assert.Equal(ExpectedSql<ChangedSinceRow>("id", changedSince: InitialLoadChangedSince), executedSql[0]);
            Assert.Equal(ExpectedSql<ChangedSinceRow>("id", changedSince: LaterRefreshChangedSince), executedSql[1]);
            Assert.Contains("'2026-10-13 12:34:56", executedSql[1]);
        }

        /// <summary>
        /// A call with a results limit gets it, and a later call without one gets every row.
        /// </summary>
        [Fact]
        public async Task ACallWithADifferentResultsLimit_RunsItsOwnStatement()
        {
            var executedSql = await RunAsync<ResultsLimitRow>(new(ResultsLimit: 10), new());

            Assert.Equal(ExpectedSql<ResultsLimitRow>("id", resultsLimit: 10), executedSql[0]);
            Assert.Equal(ExpectedSql<ResultsLimitRow>("id"), executedSql[1]);
        }

        /// <summary>
        /// A call that names a sort column sorts on it, after a call that sorted on the key.
        /// </summary>
        [Fact]
        public async Task ACallWithADifferentSortColumn_RunsItsOwnStatement()
        {
            var executedSql = await RunAsync<SortColumnRow>(new(), new(SortColumnName: nameof(GetAllAsyncTestRow.GeotabId)));

            Assert.Equal(ExpectedSql<SortColumnRow>("id"), executedSql[0]);
            Assert.Equal(ExpectedSql<SortColumnRow>(nameof(GetAllAsyncTestRow.GeotabId)), executedSql[1]);
        }

        /// <summary>
        /// A call without changedSince reads every row, even after a call with one.
        /// </summary>
        [Fact]
        public async Task ACallWithoutChangedSince_AfterOneWithIt_ReadsEveryRow()
        {
            var executedSql = await RunAsync<NoChangedSinceRow>(new(ChangedSince: LaterRefreshChangedSince), new());

            Assert.Equal(ExpectedSql<NoChangedSinceRow>("id", changedSince: LaterRefreshChangedSince), executedSql[0]);
            Assert.Equal(ExpectedSql<NoChangedSinceRow>("id"), executedSql[1]);
            Assert.DoesNotContain(" where ", executedSql[1]);
        }
    }

    /// <summary>
    /// Runs <see cref="SqlMapperExtensionsGetAllAsyncTests{TConnection}"/> in PostgreSQL's dialect.
    /// </summary>
    public class SqlMapperExtensionsGetAllAsyncPostgreSqlTests : SqlMapperExtensionsGetAllAsyncTests<Npgsql.RecordingNpgsqlConnection>
    {
    }

    /// <summary>
    /// Runs <see cref="SqlMapperExtensionsGetAllAsyncTests{TConnection}"/> in SQL Server's dialect.
    /// </summary>
    public class SqlMapperExtensionsGetAllAsyncSqlServerTests : SqlMapperExtensionsGetAllAsyncTests<Microsoft.Data.SqlClient.RecordingSqlConnection>
    {
    }

    /// <summary>
    /// Tests that <see cref="SqlMapperExtensions.GetAllAsync{T}"/> writes each call in the dialect of its own connection.
    /// It used to reuse the dialect of the first call for the entity type on every connection.
    /// </summary>
    public class SqlMapperExtensionsGetAllAsyncDialectTests
    {
        public class DialectRow : GetAllAsyncTestRow { }

        [Fact]
        public async Task TheSameTypeOnEachDialect_GetsThatDialectsStatement()
        {
            var postgreSqlConnection = new Npgsql.RecordingNpgsqlConnection();
            var sqlServerConnection = new Microsoft.Data.SqlClient.RecordingSqlConnection();

            await postgreSqlConnection.GetAllAsync<DialectRow>(null, null, 10);
            await sqlServerConnection.GetAllAsync<DialectRow>(null, null, 10);

            Assert.Equal(SqlMapperSqlBuilder.GetSqlForGetAllAsync("DialectRows", "id", null, "Npgsql", 10), Assert.Single(postgreSqlConnection.ExecutedSql));
            Assert.Equal(SqlMapperSqlBuilder.GetSqlForGetAllAsync("DialectRows", "id", null, "Microsoft.Data.SqlClient", 10), Assert.Single(sqlServerConnection.ExecutedSql));
        }
    }

    /// <summary>
    /// A connection that records the text of each command it is asked to run and returns no rows. It never touches a
    /// database. <see cref="SqlMapperExtensions"/> picks its SQL dialect from the connection type's namespace, so the
    /// concrete connections live in the providers' namespaces.
    /// </summary>
    public abstract class RecordingDbConnection : DbConnection
    {
        ConnectionState state = ConnectionState.Closed;

        public List<string> ExecutedSql { get; } = new();

        public override string ConnectionString { get; set; } = "";
        public override string Database => "recording";
        public override string DataSource => "recording";
        public override string ServerVersion => "0";
        public override ConnectionState State => state;

        public override void ChangeDatabase(string databaseName) { }
        public override void Close() => state = ConnectionState.Closed;
        public override void Open() => state = ConnectionState.Open;
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();
        protected override DbCommand CreateDbCommand() => new RecordingDbCommand(this);

        sealed class RecordingDbCommand(RecordingDbConnection connection) : DbCommand
        {
            public override string CommandText { get; set; } = "";
            public override int CommandTimeout { get; set; }
            public override CommandType CommandType { get; set; }
            public override bool DesignTimeVisible { get; set; }
            public override UpdateRowSource UpdatedRowSource { get; set; }
            protected override DbConnection DbConnection { get => connection; set { } }
            protected override DbParameterCollection DbParameterCollection => throw new NotSupportedException("GetAllAsync passes no parameters.");
            protected override DbTransaction DbTransaction { get; set; }

            public override void Cancel() { }
            public override int ExecuteNonQuery() => throw new NotSupportedException();
            public override object ExecuteScalar() => throw new NotSupportedException();
            public override void Prepare() { }
            protected override DbParameter CreateDbParameter() => throw new NotSupportedException();

            protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
            {
                connection.ExecutedSql.Add(CommandText);
                return new DataTable().CreateDataReader();
            }
        }
    }
}

namespace Npgsql
{
    /// <summary>
    /// A <see cref="MyGeotabAPIAdapter.Tests.RecordingDbConnection"/> that gets PostgreSQL's dialect.
    /// </summary>
    public sealed class RecordingNpgsqlConnection : MyGeotabAPIAdapter.Tests.RecordingDbConnection
    {
    }
}

namespace Microsoft.Data.SqlClient
{
    /// <summary>
    /// A <see cref="MyGeotabAPIAdapter.Tests.RecordingDbConnection"/> that gets SQL Server's dialect.
    /// </summary>
    public sealed class RecordingSqlConnection : MyGeotabAPIAdapter.Tests.RecordingDbConnection
    {
    }
}
