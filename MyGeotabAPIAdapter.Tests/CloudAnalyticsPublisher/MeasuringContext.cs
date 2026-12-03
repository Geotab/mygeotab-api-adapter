using Dapper;
using Microsoft.Data.SqlClient;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using Npgsql;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Common;
using System.Threading.Tasks;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The publisher's database context, for the volume measurements. Each connection the publisher opens of its own, as
    /// its reads do, is handed out with a listener on the engine's messages: PostgreSQL's notices, which carry
    /// auto_explain's plans when the connection string's start-up options load it, and SQL Server's info messages, which
    /// carry SET STATISTICS IO and TIME's output when <see cref="SqlServerStatistics"/> switches them on. Everything else
    /// is the inner context's.
    /// </summary>
    sealed class MeasuringContext(IDatabaseUnitOfWorkContext inner) : IDatabaseUnitOfWorkContext
    {
        readonly ConcurrentQueue<string> messages = new();

        /// <summary>
        /// Whether a SQL Server connection is handed out with SET STATISTICS IO and TIME on.
        /// </summary>
        public bool SqlServerStatistics { get; set; }

        /// <summary>
        /// The messages received since the last call, in order.
        /// </summary>
        public IReadOnlyList<string> TakeMessages()
        {
            var taken = new List<string>();
            while (messages.TryDequeue(out var message))
            {
                taken.Add(message);
            }
            return taken;
        }

        public async Task<NpgsqlConnection> GetStandaloneNpgsqlConnectionAsync()
        {
            var connection = await inner.GetStandaloneNpgsqlConnectionAsync();
            connection.Notice += (_, received) => messages.Enqueue(received.Notice.MessageText);
            return connection;
        }

        public async Task<SqlConnection> GetStandaloneSqlConnectionAsync()
        {
            var connection = await inner.GetStandaloneSqlConnectionAsync();
            connection.InfoMessage += (_, received) => messages.Enqueue(received.Message);
            await connection.ExecuteAsync(SqlServerStatistics ? "SET STATISTICS IO ON; SET STATISTICS TIME ON;" : "SET STATISTICS IO OFF; SET STATISTICS TIME OFF;");
            return connection;
        }

        public DataAccessProviderType ProviderType => inner.ProviderType;

        public string Id => inner.Id;

        public Databases Database => inner.Database;

        public int TimeoutSecondsForDatabaseTasks => inner.TimeoutSecondsForDatabaseTasks;

        public UnitOfWork CreateUnitOfWork(Databases database) => inner.CreateUnitOfWork(database);

        public DbConnection GetConnection() => inner.GetConnection();

        public DbTransaction GetTransaction() => inner.GetTransaction();

        public string GetUnitOfWorkId() => inner.GetUnitOfWorkId();

        public NpgsqlConnection GetNpgsqlConnection() => inner.GetNpgsqlConnection();

        public NpgsqlTransaction GetNpgsqlTransaction() => inner.GetNpgsqlTransaction();

        public SqlConnection GetSqlConnection() => inner.GetSqlConnection();

        public SqlTransaction GetSqlTransaction() => inner.GetSqlTransaction();
    }
}
