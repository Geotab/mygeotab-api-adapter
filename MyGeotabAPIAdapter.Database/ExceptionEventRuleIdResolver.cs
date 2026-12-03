#nullable enable
using MyGeotabAPIAdapter.Database.DataAccess;
using System;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Database
{
    /// <summary>
    /// Interface for a class that fills in the RuleId of ExceptionEvents2 rows that were merged before their rule reached
    /// Rules2, once it has.
    /// </summary>
    public interface IExceptionEventRuleIdResolver
    {
        /// <summary>
        /// Runs spResolveExceptionEvents2RuleIds on the current unit of work's base connection and transaction, where the
        /// ExceptionEvents2 merge runs. Call it right after the merge, before the commit. Each call does a bounded part of
        /// the work; the next calls carry on with the rest.
        /// </summary>
        /// <param name="context">The unit of work context whose unit of work runs the merge.</param>
        /// <param name="recordLastChangedUtc">The RecordLastChangedUtc to give the rows it updates: the latest of the
        /// batch just merged, so that the batch's manifest stamps cover them.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The number of rows updated, and the range of their ActiveFrom, or null when none was.</returns>
        Task<(long Count, GcapTimeRange? ActiveFromRange)> ResolveAsync(IDatabaseUnitOfWorkContext context, DateTime recordLastChangedUtc, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// The <see cref="IExceptionEventRuleIdResolver"/>.
    /// </summary>
    public class ExceptionEventRuleIdResolver : IExceptionEventRuleIdResolver
    {
        const string PostgreSqlResolveSql = @"SELECT ""ResolvedCount"", ""ActiveFromMin"", ""ActiveFromMax"" FROM public.""spResolveExceptionEvents2RuleIds""(@RecordLastChangedUtc);";
        const string SqlServerResolveSql = "EXEC [dbo].[spResolveExceptionEvents2RuleIds] @RecordLastChangedUtc = @RecordLastChangedUtc;";

        /// <inheritdoc/>
        public async Task<(long Count, GcapTimeRange? ActiveFromRange)> ResolveAsync(IDatabaseUnitOfWorkContext context, DateTime recordLastChangedUtc, CancellationToken cancellationToken = default)
        {
            var (connection, transaction) = GcapConnections.GetBase(context);
            // No command wrap: the transaction policy that runs the unit of work owns the retries, and allows each command on its transaction longer on a retry for a timeout.
            // A timeout is recorded for that policy, as a command wrap would record it, so that a failed rollback that replaces it doesn't make it a lost connection.
            return await DatabaseResilienceHelper.RunCommandsOnUnitOfWorkTransactionAsync(() =>
                ResolveAsync(connection, transaction, context.ProviderType, recordLastChangedUtc, DatabaseResilienceHelper.GetCommandTimeoutSeconds(context.TimeoutSecondsForDatabaseTasks, true), cancellationToken));
        }

        /// <summary>
        /// Runs spResolveExceptionEvents2RuleIds on <paramref name="connection"/>, in <paramref name="transaction"/>.
        /// </summary>
        internal static async Task<(long Count, GcapTimeRange? ActiveFromRange)> ResolveAsync(DbConnection connection, DbTransaction? transaction, DataAccessProviderType providerType, DateTime recordLastChangedUtc, int commandTimeoutSeconds, CancellationToken cancellationToken)
        {
            await using var command = connection.CreateCommand();
            PopulateResolveCommand(command, transaction, providerType, recordLastChangedUtc, commandTimeoutSeconds);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new InvalidOperationException("spResolveExceptionEvents2RuleIds returned no row.");
            }
            var count = reader.GetInt64(0);
            GcapTimeRange? range = count == 0 || await reader.IsDBNullAsync(1, cancellationToken) || await reader.IsDBNullAsync(2, cancellationToken)
                ? null
                : new GcapTimeRange(reader.GetDateTime(1), reader.GetDateTime(2));
            return (count, range);
        }

        /// <summary>
        /// Gives <paramref name="command"/> the call and its parameter, bound by type: the stamp as datetime2(7) or
        /// timestamp, as the merges' staged stamps are, so that no driver default rounds it out of the manifest's range.
        /// </summary>
        internal static void PopulateResolveCommand(DbCommand command, DbTransaction? transaction, DataAccessProviderType providerType, DateTime recordLastChangedUtc, int commandTimeoutSeconds)
        {
            command.Transaction = transaction;
            command.CommandTimeout = commandTimeoutSeconds;
            command.Parameters.Clear();
            switch (providerType)
            {
                case DataAccessProviderType.PostgreSQL:
                    command.CommandText = PostgreSqlResolveSql;
                    command.Parameters.Add(GcapManifestWriter.NewNpgsqlTimestampParameter("RecordLastChangedUtc", recordLastChangedUtc));
                    break;

                case DataAccessProviderType.SQLServer:
                    command.CommandText = SqlServerResolveSql;
                    command.Parameters.Add(GcapManifestWriter.NewSqlDateTime2Parameter("@RecordLastChangedUtc", recordLastChangedUtc));
                    break;

                default:
                    throw new NotSupportedException($"The '{providerType}' DataAccessProviderType is not supported.");
            }
        }
    }
}
