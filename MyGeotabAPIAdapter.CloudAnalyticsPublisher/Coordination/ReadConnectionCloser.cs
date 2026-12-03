using Dapper;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.Database.DataAccess;
using Npgsql;
using System.Data.Common;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Coordination
{
    /// <summary>
    /// Interface for closing a read's connection from outside the read, once the read has ignored its cancel, so that its
    /// statement ends on the server and releases its locks.
    /// </summary>
    public interface IReadConnectionCloser
    {
        /// <summary>
        /// Closes <paramref name="connection"/>, whose read may still be running on another thread.
        /// </summary>
        Task CloseAsync(DbConnection connection);
    }

    /// <summary>
    /// The <see cref="IReadConnectionCloser"/>. SqlClient closes a connection whose command is running on another thread.
    /// Npgsql doesn't (its close waits for the command), so on PostgreSQL the server ends the read's session instead,
    /// through another connection as the same login. A session is ended only while it's running a statement, or holding a
    /// transaction open, that started more than <see cref="ReuseGuardSeconds"/> ago, so a pooled connection reused by a
    /// new statement since the read ended is never touched.
    /// </summary>
    public sealed class PublisherReadConnectionCloser : IReadConnectionCloser
    {
        /// <summary>
        /// A statement that started this recently is a new one, not the read's.
        /// </summary>
        internal const int ReuseGuardSeconds = 2;

        readonly IDatabaseUnitOfWorkContext context;

        /// <summary>
        /// Initializes a new instance of the <see cref="PublisherReadConnectionCloser"/> class.
        /// </summary>
        /// <param name="context">The context whose standalone connections, as the publisher's login, the closer opens.</param>
        public PublisherReadConnectionCloser(IDatabaseUnitOfWorkContext context)
        {
            this.context = context;
        }

        /// <inheritdoc/>
        public async Task CloseAsync(DbConnection connection)
        {
            if (connection is NpgsqlConnection npgsqlConnection)
            {
                var processId = npgsqlConnection.ProcessID;
                await using var terminating = await PublisherConnections.OpenAsync(context);
                await terminating.ExecuteAsync(new CommandDefinition(TerminateSql, new { ProcessId = processId }, null, PublisherLeaseStore.CommandTimeoutSeconds));
                return;
            }
            await connection.DisposeAsync();
        }

        /// <summary>
        /// The statement that ends the PostgreSQL session @ProcessId if it's still running the read.
        /// </summary>
        internal static string TerminateSql =>
            "SELECT pg_catalog.pg_terminate_backend(a.pid) FROM pg_catalog.pg_stat_activity a " +
            "WHERE a.pid = @ProcessId AND a.datname = pg_catalog.current_database() AND a.state <> 'idle' " +
            $"AND a.query_start < pg_catalog.now() - INTERVAL '{ReuseGuardSeconds} seconds';";
    }
}
