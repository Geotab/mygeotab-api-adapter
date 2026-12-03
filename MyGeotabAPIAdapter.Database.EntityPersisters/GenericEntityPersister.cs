#nullable enable
using Dapper;
using Dapper.Contrib.Extensions;
using FastMember;
using Microsoft.Data.SqlClient;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.Models;
using NLog;
using Npgsql;
using NpgsqlTypes;
using Polly;
using Polly.Wrap;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using static Dapper.SqlMapper;

namespace MyGeotabAPIAdapter.Database.EntityPersisters
{
    /// <summary>
    /// A generic class with methods involving the persistence of <typeparamref name="T"/> entities to a corresponding database table.
    /// </summary>
    public class GenericEntityPersister<T> : IGenericEntityPersister<T> where T : class, IDbEntity
    {
        // Obtain the type parameter type.
        readonly Type typeParameterType = typeof(T);

        const int MinimumEntityCountForBulkOperations = 1;
        const string EntityIdFieldName = "id";
        const int BulkOperationBatchSize = 10000;

        // Polly-related items:
        const int MaxRetries = 10;
        AsyncPolicyWrap bulkDeleteAsyncDatabaseCommandTimeoutAndRetryPolicyWrap = null;
        AsyncPolicyWrap bulkInsertAsyncDatabaseCommandTimeoutAndRetryPolicyWrap = null;
        AsyncPolicyWrap bulkUpdateAsyncDatabaseCommandTimeoutAndRetryPolicyWrap = null;

        readonly IEntityPersistenceLogger entityPersistenceLogger;
        readonly Logger logger = LogManager.GetCurrentClassLogger();

        /// <summary>
        /// Initializes a new instance of the <see cref="GenericEntityPersister{T}"/> class.
        /// </summary>
        /// <param name="entityPersistenceLogger">The <see cref="IEntityPersistenceLogger"/> to use.</param>
        public GenericEntityPersister(IEntityPersistenceLogger entityPersistenceLogger)
        {
            this.entityPersistenceLogger = entityPersistenceLogger;
        }

        /// <summary>
        /// Bulk deletes entities from s PostgreSQL database table.
        /// </summary>
        /// <param name="pgContext">The <see cref="IDatabaseUnitOfWorkContext"/> to use.</param>
        /// <param name="entitiesToDelete">The list of entities to be bulk deleted.</param>
        /// <param name="destinationTableName">The name of the database table from which the <paramref name="entitiesToDelete"/> are to be bulk deleted.</param>
        /// <param name="useStandaloneDbConnection">USE WITH EXTREME CAUTION! Should be set to <c>false</c> except when there is a specific need to operate outside of a <see cref="UnitOfWork"/> or database transaction and where doing so would not lead to any data integrity issues.</param>
        /// <returns></returns>
        async Task BulkDeletePostgreSQLAsync(IDatabaseUnitOfWorkContext pgContext, IEnumerable<T> entitiesToDelete, string destinationTableName, bool useStandaloneDbConnection = false)
        {
            // Format table name for schema-qualified names
            var formattedTableName = SqlMapperExtensions.FormatTableNameForSql(destinationTableName, "npgsqlconnection");
            var tempTableName = $"_MyGeotabAPIAdapter_BulkDelete_{destinationTableName.Replace(".", "_")}";
            string sql = "";
            var deletedRecordCount = 0;

            // Setup command timeout and retry policies.
            if (bulkDeleteAsyncDatabaseCommandTimeoutAndRetryPolicyWrap == null)
            {
                bulkDeleteAsyncDatabaseCommandTimeoutAndRetryPolicyWrap = DatabaseResilienceHelper.CreateAsyncPolicyWrapForDatabaseCommandTimeoutAndRetry<Exception>(pgContext.TimeoutSecondsForDatabaseTasks, MaxRetries, logger);
            }

            // Create a temporary table with just the key field.
            async Task CreateTempTableAsync(NpgsqlConnection npgSqlConnection, NpgsqlTransaction? npgSqlTransaction, int timeoutSeconds)
            {
                sql = $"CREATE TEMP TABLE \"{tempTableName}\" AS SELECT \"{EntityIdFieldName}\" FROM {formattedTableName} WHERE FALSE;";
                _ = await npgSqlConnection.ExecuteAsync(sql, null, npgSqlTransaction, timeoutSeconds);
            }

            // Write records to be deleted into the temporary table.
            async Task WriteToTempTableAsync(NpgsqlConnection npgSqlConnection, NpgsqlTransaction? npgSqlTransaction, int timeoutSeconds)
            {
#pragma warning disable VSTHRD103 // This COPY writes synchronously on purpose, like BeginBinaryImport, StartRow and Complete: WriteAsync per value would add a state machine to every column of the bulk-insert path.
                using var writer = npgSqlConnection.BeginBinaryImport($"COPY \"{tempTableName}\" (\"{EntityIdFieldName}\") FROM STDIN (FORMAT BINARY)");
                writer.Timeout = TimeSpan.FromSeconds(timeoutSeconds);
                foreach (var entity in entitiesToDelete)
                {
                    writer.StartRow();
                    var entityIdValue = entity.GetType().GetProperty(EntityIdFieldName).GetValue(entity);
                    writer.Write(entityIdValue);
                }
                writer.Complete();
#pragma warning restore VSTHRD103
            }

            // Perform the actual deletion of records from the destination table.
            async Task DeleteFromDestinationTableAsync(NpgsqlConnection npgSqlConnection, NpgsqlTransaction? npgSqlTransaction, int timeoutSeconds)
            {
                sql = $"DELETE FROM {formattedTableName} D USING \"{tempTableName}\" T WHERE T.\"{EntityIdFieldName}\" = D.\"{EntityIdFieldName}\";";
                deletedRecordCount = await npgSqlConnection.ExecuteAsync(sql, null, npgSqlTransaction, timeoutSeconds);
            }

            // Drop the temporary table.
            async Task DropTempTableAsync(NpgsqlConnection npgSqlConnection, NpgsqlTransaction? npgSqlTransaction, int timeoutSeconds)
            {
                sql = $"DROP TABLE \"{tempTableName}\";";
                _ = await npgSqlConnection.ExecuteAsync(sql, null, npgSqlTransaction, timeoutSeconds);
            }

            if (useStandaloneDbConnection == false)
            {
                // Obtain the unit of work's database connection and transaction, and run each step in an execution of its own of the command timeout and retry policy wrap.
                var npgSqlConnection = pgContext.GetNpgsqlConnection();
                var npgSqlTransaction = pgContext.GetNpgsqlTransaction();
                await ExecuteEachStepAsync<NpgsqlConnection, NpgsqlTransaction>(bulkDeleteAsyncDatabaseCommandTimeoutAndRetryPolicyWrap, npgSqlConnection, npgSqlTransaction, [CreateTempTableAsync, WriteToTempTableAsync, DeleteFromDestinationTableAsync, DropTempTableAsync]);
            }
            else
            {
                // Run all of the steps in each attempt, on a standalone database connection of the attempt's own and in a transaction of its own. A timeout can break the connection it happened on (a COPY's does), so a retry has to open a new one, and the temporary table lives in the session of the attempt that created it, so the whole sequence has to run again. The transaction rolls back whatever an attempt that fails did, so the next attempt finds every record it has to delete.
                await ExecuteStepsOnStandaloneConnectionAsync<NpgsqlConnection, NpgsqlTransaction>(bulkDeleteAsyncDatabaseCommandTimeoutAndRetryPolicyWrap, pgContext.GetStandaloneNpgsqlConnectionAsync, true, () => deletedRecordCount = 0, [CreateTempTableAsync, WriteToTempTableAsync, DeleteFromDestinationTableAsync, DropTempTableAsync]);
            }

            // Verify that all records were deleted or throw an exception.
            if (deletedRecordCount != entitiesToDelete.Count())
            {
                throw new Exception($"Only {deletedRecordCount} of the {entitiesToDelete.Count()} target records were bulk-deleted from the {destinationTableName} table. Database transaction will be rolled back.");
            }
        }

        /// <summary>
        /// Bulk deletes entities from s SQL Server database table.
        /// </summary>
        /// <param name="sqlContext">The <see cref="IDatabaseUnitOfWorkContext"/> to use.</param>
        /// <param name="entitiesToDelete">The list of entities to be bulk deleted.</param>
        /// <param name="destinationTableName">The name of the database table from which the <paramref name="entitiesToDelete"/> are to be bulk deleted.</param>
        /// <param name="useStandaloneDbConnection">USE WITH EXTREME CAUTION! Should be set to <c>false</c> except when there is a specific need to operate outside of a <see cref="UnitOfWork"/> or database transaction and where doing so would not lead to any data integrity issues.</param>
        /// <returns></returns>
        async Task BulkDeleteSqlServerAsync(IDatabaseUnitOfWorkContext sqlContext, IEnumerable<T> entitiesToDelete, string destinationTableName, bool useStandaloneDbConnection = false)
        {
            // Format table name for schema-qualified names
            var formattedTableName = SqlMapperExtensions.FormatTableNameForSql(destinationTableName, "sqlconnection");
            var tempTableName = $"#_MyGeotabAPIAdapter_BulkDelete_{destinationTableName.Replace(".", "_")}";
            var clusteredIndexName = $"IX_{tempTableName}";
            string sql = "";
            var deletedRecordCount = 0;

            // Setup command timeout and retry policies.
            if (bulkDeleteAsyncDatabaseCommandTimeoutAndRetryPolicyWrap == null)
            {
                bulkDeleteAsyncDatabaseCommandTimeoutAndRetryPolicyWrap = DatabaseResilienceHelper.CreateAsyncPolicyWrapForDatabaseCommandTimeoutAndRetry<Exception>(sqlContext.TimeoutSecondsForDatabaseTasks, MaxRetries, logger);
            }

            // Create a temporary table.
            async Task CreateTempTableAsync(SqlConnection sqlConnection, SqlTransaction? sqlTransaction, int timeoutSeconds)
            {
                sql = $"SELECT [{EntityIdFieldName}] INTO [{tempTableName}] FROM {formattedTableName} WHERE (1 = 0);";
                _ = await sqlConnection.ExecuteAsync(sql, null, sqlTransaction, timeoutSeconds);
            }

            // Write records to be deleted into the temporary table using SqlBulkCopy.
            async Task WriteToTempTableAsync(SqlConnection sqlConnection, SqlTransaction? sqlTransaction, int timeoutSeconds)
            {
                using var sqlBulkCopy = new SqlBulkCopy(sqlConnection, SqlBulkCopyOptions.KeepIdentity, sqlTransaction);
                sqlBulkCopy.DestinationTableName = tempTableName;
                sqlBulkCopy.BatchSize = BulkOperationBatchSize;
                sqlBulkCopy.BulkCopyTimeout = timeoutSeconds;
                sqlBulkCopy.ColumnMappings.Add(EntityIdFieldName, EntityIdFieldName);
                var insertableProperties = new string[] { EntityIdFieldName };
                using var reader = ObjectReader.Create(entitiesToDelete, insertableProperties);
                await sqlBulkCopy.WriteToServerAsync(reader);
            }

            // Create a clustered index on the temporary table.
            async Task CreateIndexAsync(SqlConnection sqlConnection, SqlTransaction? sqlTransaction, int timeoutSeconds)
            {
                sql = $"CREATE CLUSTERED INDEX [{clusteredIndexName}] ON [{tempTableName}] ( [{EntityIdFieldName}] ASC );";
                _ = await sqlConnection.ExecuteAsync(sql, null, sqlTransaction, timeoutSeconds);
            }

            // Perform the actual deletion of records from the destination table.
            async Task DeleteFromDestinationTableAsync(SqlConnection sqlConnection, SqlTransaction? sqlTransaction, int timeoutSeconds)
            {
                sql = $"DELETE D FROM {formattedTableName} D INNER JOIN [{tempTableName}] T ON (T.[{EntityIdFieldName}] = D.[{EntityIdFieldName}]);";
                deletedRecordCount = await sqlConnection.ExecuteAsync(sql, null, sqlTransaction, timeoutSeconds);
            }

            // Drop the temporary table.
            async Task DropTempTableAsync(SqlConnection sqlConnection, SqlTransaction? sqlTransaction, int timeoutSeconds)
            {
                sql = $"DROP TABLE [{tempTableName}];";
                _ = await sqlConnection.ExecuteAsync(sql, null, sqlTransaction, timeoutSeconds);
            }

            if (useStandaloneDbConnection == false)
            {
                // Obtain the unit of work's database connection and transaction, and run each step in an execution of its own of the command timeout and retry policy wrap.
                var sqlConnection = sqlContext.GetSqlConnection();
                var sqlTransaction = sqlContext.GetSqlTransaction();
                await ExecuteEachStepAsync<SqlConnection, SqlTransaction>(bulkDeleteAsyncDatabaseCommandTimeoutAndRetryPolicyWrap, sqlConnection, sqlTransaction, [CreateTempTableAsync, WriteToTempTableAsync, CreateIndexAsync, DeleteFromDestinationTableAsync, DropTempTableAsync]);
            }
            else
            {
                // Run all of the steps in each attempt, on a standalone database connection of the attempt's own and in a transaction of its own. A timeout can break the connection it happened on, so a retry has to open a new one, and the temporary table lives in the session of the attempt that created it, so the whole sequence has to run again. The transaction rolls back whatever an attempt that fails did, so the next attempt finds every record it has to delete.
                await ExecuteStepsOnStandaloneConnectionAsync<SqlConnection, SqlTransaction>(bulkDeleteAsyncDatabaseCommandTimeoutAndRetryPolicyWrap, sqlContext.GetStandaloneSqlConnectionAsync, true, () => deletedRecordCount = 0, [CreateTempTableAsync, WriteToTempTableAsync, CreateIndexAsync, DeleteFromDestinationTableAsync, DropTempTableAsync]);
            }

            // Verify that all records were deleted or throw an exception.
            if (deletedRecordCount != entitiesToDelete.Count())
            {
                throw new Exception($"Only {deletedRecordCount} of the {entitiesToDelete.Count()} target records were bulk-deleted from the {destinationTableName} table. Database transaction will be rolled-back.");
            }
        }

        /// <summary>
        /// Bulk inserts entities into a PostgreSQL database table using <see cref="NpgsqlConnection.BeginBinaryImport(string)"/>.
        /// </summary>
        /// <param name="pgContext">The <see cref="IDatabaseUnitOfWorkContext"/> to use.</param>
        /// <param name="entitiesToInsert">The list of entities to be bulk inserted.</param>
        /// <param name="destinationTableName">The name of the database table into which the <paramref name="entitiesToInsert"/> are to be bulk inserted.</param>
        /// <param name="useStandaloneDbConnection">USE WITH EXTREME CAUTION! Should be set to <c>false</c> except when there is a specific need to operate outside of a <see cref="UnitOfWork"/> or database transaction and where doing so would not lead to any data integrity issues.</param>
        /// <returns></returns>
        async Task BulkInsertPostgreSQLAsync(IDatabaseUnitOfWorkContext pgContext, IEnumerable<T> entitiesToInsert, string destinationTableName, bool useStandaloneDbConnection = false)
        {
            // Format table name for schema-qualified names
            var formattedTableName = SqlMapperExtensions.FormatTableNameForSql(destinationTableName, "npgsqlconnection");
            var insertableProperties = PropertyHelper.GetInsertablePropertyNames(typeof(T));

            // Setup a database command timeout and retry policy wrap.
            if (bulkInsertAsyncDatabaseCommandTimeoutAndRetryPolicyWrap == null)
            {
                bulkInsertAsyncDatabaseCommandTimeoutAndRetryPolicyWrap = DatabaseResilienceHelper.CreateAsyncPolicyWrapForDatabaseCommandTimeoutAndRetry<Exception>(pgContext.TimeoutSecondsForDatabaseTasks, MaxRetries, logger);
            }

            // Write the records into the destination table.
            async Task WriteToDestinationTableAsync(NpgsqlConnection npgSqlConnection, NpgsqlTransaction? npgSqlTransaction, int timeoutSeconds)
            {
#pragma warning disable VSTHRD103 // This COPY writes synchronously on purpose, like BeginBinaryImport, StartRow and Complete: WriteAsync per value would add a state machine to every column of the bulk-insert path.
                using var writer = npgSqlConnection.BeginBinaryImport($"COPY {formattedTableName} ({string.Join(", ", insertableProperties.Select(p => $"\"{p}\""))}) FROM STDIN (FORMAT BINARY)");
                writer.Timeout = TimeSpan.FromSeconds(timeoutSeconds);
                foreach (var entity in entitiesToInsert)
                {
                    writer.StartRow();
                    foreach (var insertableProperty in insertableProperties)
                    {
                        var propertyValue = entity.GetType().GetProperty(insertableProperty)?.GetValue(entity);
                        if (propertyValue != null)
                        {
                            if (propertyValue is DateTime dateTimeValue)
                            {
                                if (dateTimeValue.Kind == DateTimeKind.Unspecified)
                                {
                                    // Convert DateTimeKind.Unspecified to DateTimeKind.Utc
                                    dateTimeValue = DateTime.SpecifyKind(dateTimeValue, DateTimeKind.Utc);
                                }

                                // Specify NpgsqlDbType as TimestampTz to ensure correct mapping
                                writer.Write(dateTimeValue, NpgsqlDbType.TimestampTz);
                            }
                            else
                            {
                                // For properties of other types, use the GetNpgsqlDbType method.
                                var npgDbType = GetNpgsqlDbType(propertyValue.GetType());
                                writer.Write(propertyValue, npgDbType);
                            }
                        }
                        else
                        {
                            writer.WriteNull();
                        }
                    }
                }
                writer.Complete();
#pragma warning restore VSTHRD103
            }

            if (useStandaloneDbConnection == false)
            {
                // Obtain the unit of work's database connection, and run the step in an execution of the command timeout and retry policy wrap. The COPY runs in the unit of work's transaction, which is the connection's.
                var npgSqlConnection = pgContext.GetNpgsqlConnection();
                await ExecuteEachStepAsync<NpgsqlConnection, NpgsqlTransaction>(bulkInsertAsyncDatabaseCommandTimeoutAndRetryPolicyWrap, npgSqlConnection, null, [WriteToDestinationTableAsync]);
            }
            else
            {
                // Run the COPY in each attempt on a standalone database connection of the attempt's own and in a transaction of its own. A COPY that times out breaks its connection, so a retry has to open a new one. The server doesn't stop a COPY that the client gave up on, and without a transaction it could still commit the attempt's records; in the transaction, nothing commits without the attempt's own commit, so a retry never runs into records that an attempt that failed inserted.
                await ExecuteStepsOnStandaloneConnectionAsync<NpgsqlConnection, NpgsqlTransaction>(bulkInsertAsyncDatabaseCommandTimeoutAndRetryPolicyWrap, pgContext.GetStandaloneNpgsqlConnectionAsync, true, null, [WriteToDestinationTableAsync]);
            }
        }

        /// <summary>
        /// Bulk inserts entities into a SQL Server database table using <see cref="SqlBulkCopy"/>.
        /// </summary>
        /// <param name="sqlContext">The <see cref="IDatabaseUnitOfWorkContext"/> to use.</param>
        /// <param name="entitiesToInsert">The list of entities to be bulk inserted.</param>
        /// <param name="destinationTableName">The name of the database table into which the <paramref name="entitiesToInsert"/> are to be bulk inserted.</param>
        /// <param name="useStandaloneDbConnection">USE WITH EXTREME CAUTION! Should be set to <c>false</c> except when there is a specific need to operate outside of a <see cref="UnitOfWork"/> or database transaction and where doing so would not lead to any data integrity issues.</param>
        /// <returns></returns>
        async Task BulkInsertSqlServerAsync(IDatabaseUnitOfWorkContext sqlContext, IEnumerable<T> entitiesToInsert, string destinationTableName, bool useStandaloneDbConnection = false)
        {
            // Format table name for schema-qualified names
            var formattedTableName = SqlMapperExtensions.FormatTableNameForSql(destinationTableName, "sqlconnection");

            // Setup a database command timeout and retry policy wrap.
            if (bulkInsertAsyncDatabaseCommandTimeoutAndRetryPolicyWrap == null)
            {
                bulkInsertAsyncDatabaseCommandTimeoutAndRetryPolicyWrap = DatabaseResilienceHelper.CreateAsyncPolicyWrapForDatabaseCommandTimeoutAndRetry<Exception>(sqlContext.TimeoutSecondsForDatabaseTasks, MaxRetries, logger);
            }

            // Write the records into the destination table using SqlBulkCopy.
            async Task WriteToDestinationTableAsync(SqlConnection sqlConnection, SqlTransaction? sqlTransaction, int timeoutSeconds)
            {
                using var sqlBulkCopy = new SqlBulkCopy(sqlConnection, SqlBulkCopyOptions.Default, sqlTransaction);
                sqlBulkCopy.DestinationTableName = formattedTableName;
                sqlBulkCopy.BatchSize = BulkOperationBatchSize;
                sqlBulkCopy.BulkCopyTimeout = timeoutSeconds;
                var insertableProperties = PropertyHelper.GetInsertablePropertyNames(typeof(T));
                foreach (var insertableProperty in insertableProperties)
                {
                    sqlBulkCopy.ColumnMappings.Add(insertableProperty, insertableProperty);
                }
                using var reader = ObjectReader.Create(entitiesToInsert, insertableProperties);
                await sqlBulkCopy.WriteToServerAsync(reader);
            }

            if (useStandaloneDbConnection == false)
            {
                // Obtain the unit of work's database connection and transaction, and run the step in an execution of the command timeout and retry policy wrap.
                var sqlConnection = sqlContext.GetSqlConnection();
                var sqlTransaction = sqlContext.GetSqlTransaction();
                await ExecuteEachStepAsync<SqlConnection, SqlTransaction>(bulkInsertAsyncDatabaseCommandTimeoutAndRetryPolicyWrap, sqlConnection, sqlTransaction, [WriteToDestinationTableAsync]);
            }
            else
            {
                // Run the bulk copy in each attempt on a standalone database connection of the attempt's own and in a transaction of its own. A timeout can break the connection it happened on, so a retry has to open a new one. Without a transaction, SqlBulkCopy commits each batch as it goes; in the transaction, nothing commits without the attempt's own commit, so a retry never runs into records that an attempt that failed inserted.
                await ExecuteStepsOnStandaloneConnectionAsync<SqlConnection, SqlTransaction>(bulkInsertAsyncDatabaseCommandTimeoutAndRetryPolicyWrap, sqlContext.GetStandaloneSqlConnectionAsync, true, null, [WriteToDestinationTableAsync]);
            }
        }

        /// <summary>
        /// Bulk updates entities in a PostgreSQL database table.
        /// </summary>
        /// <param name="pgContext">The <see cref="IDatabaseUnitOfWorkContext"/> to use.</param>
        /// <param name="entitiesToUpdate">The list of entities to be bulk updated.</param>
        /// <param name="destinationTableName">The name of the database table to be updated with the <paramref name="entitiesToUpdate"/>.</param>
        /// <param name="useStandaloneDbConnection">USE WITH EXTREME CAUTION! Should be set to <c>false</c> except when there is a specific need to operate outside of a <see cref="UnitOfWork"/> or database transaction and where doing so would not lead to any data integrity issues.</param>
        /// <returns></returns>
        /// <exception cref="Exception"></exception>
        public async Task BulkUpdatePostgreSQLAsync(IDatabaseUnitOfWorkContext pgContext, IEnumerable<T> entitiesToUpdate, string destinationTableName, bool useStandaloneDbConnection = false)
        {
            // Format table name for schema-qualified names
            var formattedTableName = SqlMapperExtensions.FormatTableNameForSql(destinationTableName, "npgsqlconnection");
            var tempTableName = $"temp_{destinationTableName.Replace(".", "_")}";
            var indexName = $"ix_{tempTableName}";
            string sql = "";
            var updatedRecordCount = 0;

            // Setup command timeout and retry policies.
            if (bulkUpdateAsyncDatabaseCommandTimeoutAndRetryPolicyWrap == null)
            {
                bulkUpdateAsyncDatabaseCommandTimeoutAndRetryPolicyWrap = DatabaseResilienceHelper.CreateAsyncPolicyWrapForDatabaseCommandTimeoutAndRetry<Exception>(pgContext.TimeoutSecondsForDatabaseTasks, MaxRetries, logger);
            }

            // Build SQL statement required for creating a temporary table with the selected columns from the destination table.
            var allProperties = PropertyHelper.GetAllWriteablePropertyNames(typeof(T));
            var insertableProperties = PropertyHelper.GetInsertablePropertyNames(typeof(T));
            var keyAndUpdatableProperties = PropertyHelper.GetKeyAndUpdatablePropertyNames(typeof(T));
            var sqlBuilder = new StringBuilder();
            sqlBuilder.Append($"CREATE TEMP TABLE \"{tempTableName}\" AS ");
            sqlBuilder.Append($"SELECT \"{EntityIdFieldName}\"");

            foreach (var property in insertableProperties)
            {
                if (property != EntityIdFieldName)
                {
                    sqlBuilder.Append($", \"{property}\"");
                }
            }

            sqlBuilder.Append($" FROM {formattedTableName} WHERE false;");
            string sqlForTempTableCreate = sqlBuilder.ToString();

            // Build SQL statement required for update of the entitiesToUpdate in the destination table using the entities that will be bulk inserted into the temporary table.
            sqlBuilder = new StringBuilder();
            sqlBuilder.Append($"UPDATE {formattedTableName} AS D ");
            sqlBuilder.Append($"SET ");
            var firstPropertyAddedToSql = false;
            foreach (var insertableProperty in insertableProperties)
            {
                if (firstPropertyAddedToSql)
                {
                    sqlBuilder.Append($", \"{insertableProperty}\" = T.\"{insertableProperty}\"");
                }
                else
                {
                    sqlBuilder.Append($"\"{insertableProperty}\" = T.\"{insertableProperty}\"");
                    firstPropertyAddedToSql = true;
                }
            }
            sqlBuilder.Append($" FROM \"{tempTableName}\" AS T ");
            sqlBuilder.Append($"WHERE T.\"{EntityIdFieldName}\" = D.\"{EntityIdFieldName}\";");
            var sqlForDestinationTableUpdate = sqlBuilder.ToString();

            // Drop the temporary table if the session already has one: a pooled connection whose reset is turned off (No Reset On Close) keeps that of an attempt that failed. Standalone database connections only. Qualified with pg_temp so that it can never drop a permanent table of the same name.
            async Task DropLeftoverTempTableAsync(NpgsqlConnection npgSqlConnection, NpgsqlTransaction? npgSqlTransaction, int timeoutSeconds)
            {
                sql = $"DROP TABLE IF EXISTS pg_temp.\"{tempTableName}\";";
                _ = await npgSqlConnection.ExecuteAsync(sql, null, npgSqlTransaction, timeoutSeconds);
            }

            // Create a temporary table.
            async Task CreateTempTableAsync(NpgsqlConnection npgSqlConnection, NpgsqlTransaction? npgSqlTransaction, int timeoutSeconds)
            {
                _ = await npgSqlConnection.ExecuteAsync(sqlForTempTableCreate, null, npgSqlTransaction, timeoutSeconds);
            }

            // Write records to be updated into the temporary table using NpgsqlBinaryImport.
            async Task WriteToTempTableAsync(NpgsqlConnection npgSqlConnection, NpgsqlTransaction? npgSqlTransaction, int timeoutSeconds)
            {
#pragma warning disable VSTHRD103 // This COPY writes synchronously on purpose, like BeginBinaryImport, StartRow and Complete: WriteAsync per value would add a state machine to every column of the bulk-insert path.
                using var writer = npgSqlConnection.BeginBinaryImport($"COPY \"{tempTableName}\" ({string.Join(", ", keyAndUpdatableProperties.Select(p => $"\"{p}\""))}) FROM STDIN (FORMAT BINARY)");
                writer.Timeout = TimeSpan.FromSeconds(timeoutSeconds);
                foreach (var entity in entitiesToUpdate)
                {
                    writer.StartRow();
                    foreach (var property in keyAndUpdatableProperties)
                    {
                        var propertyValue = entity.GetType().GetProperty(property)?.GetValue(entity);
                        if (propertyValue != null)
                        {
                            if (propertyValue is DateTime dateTimeValue)
                            {
                                if (dateTimeValue.Kind == DateTimeKind.Unspecified)
                                {
                                    // Convert DateTimeKind.Unspecified to DateTimeKind.Utc
                                    dateTimeValue = DateTime.SpecifyKind(dateTimeValue, DateTimeKind.Utc);
                                }

                                // Specify NpgsqlDbType as TimestampTz to ensure correct mapping
                                writer.Write(dateTimeValue, NpgsqlDbType.TimestampTz);
                            }
                            else
                            {
                                // For properties of other types, use the GetNpgsqlDbType method.
                                var npgDbType = GetNpgsqlDbType(propertyValue.GetType());
                                writer.Write(propertyValue, npgDbType);
                            }
                        }
                        else
                        {
                            writer.WriteNull();
                        }
                    }
                }
                writer.Complete();
#pragma warning restore VSTHRD103
            }

            // Create an index on the temporary table.
            async Task CreateIndexAsync(NpgsqlConnection npgSqlConnection, NpgsqlTransaction? npgSqlTransaction, int timeoutSeconds)
            {
                sql = $"CREATE INDEX \"{indexName}\" ON \"{tempTableName}\" (\"{EntityIdFieldName}\");";
                _ = await npgSqlConnection.ExecuteAsync(sql, null, npgSqlTransaction, timeoutSeconds);
            }

            // Perform the actual update of records in the destination table.
            async Task UpdateDestinationTableAsync(NpgsqlConnection npgSqlConnection, NpgsqlTransaction? npgSqlTransaction, int timeoutSeconds)
            {
                updatedRecordCount = await npgSqlConnection.ExecuteAsync(sqlForDestinationTableUpdate, null, npgSqlTransaction, timeoutSeconds);
            }

            // Drop the temporary table.
            async Task DropTempTableAsync(NpgsqlConnection npgSqlConnection, NpgsqlTransaction? npgSqlTransaction, int timeoutSeconds)
            {
                sql = $"DROP TABLE \"{tempTableName}\";";
                _ = await npgSqlConnection.ExecuteAsync(sql, null, npgSqlTransaction, timeoutSeconds);
            }

            if (useStandaloneDbConnection == false)
            {
                // Obtain the unit of work's database connection and transaction, and run each step in an execution of its own of the command timeout and retry policy wrap.
                var npgSqlConnection = pgContext.GetNpgsqlConnection();
                var npgSqlTransaction = pgContext.GetNpgsqlTransaction();
                await ExecuteEachStepAsync<NpgsqlConnection, NpgsqlTransaction>(bulkUpdateAsyncDatabaseCommandTimeoutAndRetryPolicyWrap, npgSqlConnection, npgSqlTransaction, [CreateTempTableAsync, WriteToTempTableAsync, CreateIndexAsync, UpdateDestinationTableAsync, DropTempTableAsync]);
            }
            else
            {
                // Run all of the steps in each attempt, on a standalone database connection of the attempt's own, with no transaction spanning them: each statement, the COPY included, commits on its own. A timeout can break the connection it happened on (a COPY's does), so a retry has to open a new one, and the temporary table lives in the session of the attempt that created it, so the whole sequence has to run again, starting with the drop of a temporary table that the session kept from an attempt that failed. The update can be repeated: it sets the same values again.
                await ExecuteStepsOnStandaloneConnectionAsync<NpgsqlConnection, NpgsqlTransaction>(bulkUpdateAsyncDatabaseCommandTimeoutAndRetryPolicyWrap, pgContext.GetStandaloneNpgsqlConnectionAsync, false, () => updatedRecordCount = 0, [DropLeftoverTempTableAsync, CreateTempTableAsync, WriteToTempTableAsync, CreateIndexAsync, UpdateDestinationTableAsync, DropTempTableAsync]);
            }

            // Verify that all records were updated or throw an exception.
            if (updatedRecordCount != entitiesToUpdate.Count())
            {
                throw new Exception($"Only {updatedRecordCount} of the {entitiesToUpdate.Count()} target records were bulk-updated in the {destinationTableName} table. Database transaction will be rolled-back.");
            }
        }

        /// <summary>
        /// Bulk updates entities in a SQL Server database table.
        /// </summary>
        /// <param name="sqlContext">The <see cref="IDatabaseUnitOfWorkContext"/> to use.</param>
        /// <param name="entitiesToUpdate">The list of entities to be bulk updated.</param>
        /// <param name="destinationTableName">The name of the database table to be updated with the <paramref name="entitiesToUpdate"/>.</param>
        /// <param name="useStandaloneDbConnection">USE WITH EXTREME CAUTION! Should be set to <c>false</c> except when there is a specific need to operate outside of a <see cref="UnitOfWork"/> or database transaction and where doing so would not lead to any data integrity issues.</param>
        /// <returns></returns>
        async Task BulkUpdateSqlServerAsync(IDatabaseUnitOfWorkContext sqlContext, IEnumerable<T> entitiesToUpdate, string destinationTableName, bool useStandaloneDbConnection = false)
        {
            // Format table name for schema-qualified names
            var formattedTableName = SqlMapperExtensions.FormatTableNameForSql(destinationTableName, "sqlconnection");
            var tempTableName = $"#_MyGeotabAPIAdapter_BulkUpdate_{destinationTableName.Replace(".", "_")}";
            var clusteredIndexName = $"IX_{tempTableName}";

            var sql = "";
            var returnVal = 0;
            var updatedRecordCount = 0;

            // Setup command timeout and retry policies.
            if (bulkUpdateAsyncDatabaseCommandTimeoutAndRetryPolicyWrap == null)
            {
                bulkUpdateAsyncDatabaseCommandTimeoutAndRetryPolicyWrap = DatabaseResilienceHelper.CreateAsyncPolicyWrapForDatabaseCommandTimeoutAndRetry<Exception>(sqlContext.TimeoutSecondsForDatabaseTasks, MaxRetries, logger);
            }

            // Build SQL statement required for bulk insert of the entitiesToUpdate into a temporary table.
            var allProperties = PropertyHelper.GetAllWriteablePropertyNames(typeof(T));
            var insertableProperties = PropertyHelper.GetInsertablePropertyNames(typeof(T));
            var keyAndUpdatableProperties = PropertyHelper.GetKeyAndUpdatablePropertyNames(typeof(T));
            var sqlBuilder = new StringBuilder();
            sqlBuilder.Append($"SELECT [{EntityIdFieldName}]");
            foreach (var property in insertableProperties)
            {
                // Exclude id column name since it was already added.
                if (property != EntityIdFieldName)
                {
                    sqlBuilder.Append($", [{property}]");
                }
            }
            sqlBuilder.Append($" INTO [{tempTableName}] FROM {formattedTableName} WHERE (1 = 0);");
            var sqlForTempTableInsert = sqlBuilder.ToString();

            // Build SQL statement required for update of the entitiesToUpdate in the destination table using the entities that will be bulk inserted into the temporary table.
            sqlBuilder = new StringBuilder();
            var firstPropertyAddedToSql = false;
            //sqlBuilder.Append($"UPDATE D WITH (ROWLOCK) SET ");
            sqlBuilder.Append($"UPDATE D SET ");
            foreach (var insertableProperty in insertableProperties)
            {
                if (firstPropertyAddedToSql)
                {
                    sqlBuilder.Append($", D.[{insertableProperty}] = T.[{insertableProperty}]");
                }
                else
                {
                    sqlBuilder.Append($"D.[{insertableProperty}] = T.[{insertableProperty}]");
                    firstPropertyAddedToSql |= true;
                }
            }
            sqlBuilder.Append($" FROM {formattedTableName} D INNER JOIN [{tempTableName}] T ON (T.[{EntityIdFieldName}] = D.[{EntityIdFieldName}]);");
            var sqlForDestinationTableUpdate = sqlBuilder.ToString();

            // Drop the temporary table if the session already has one. A defence only: SqlClient resets a pooled connection's session before it is reused, which drops its temporary tables, so a new attempt shouldn't find the table of one that failed; if one ever does, the drop keeps the retry from failing on it. Standalone database connections only.
            async Task DropLeftoverTempTableAsync(SqlConnection sqlConnection, SqlTransaction? sqlTransaction, int timeoutSeconds)
            {
                sql = $"IF OBJECT_ID(N'tempdb..{tempTableName}') IS NOT NULL DROP TABLE [{tempTableName}];";
                returnVal = await sqlConnection.ExecuteAsync(sql, null, sqlTransaction, timeoutSeconds);
            }

            // Create a temporary table.
            async Task CreateTempTableAsync(SqlConnection sqlConnection, SqlTransaction? sqlTransaction, int timeoutSeconds)
            {
                _ = await sqlConnection.ExecuteAsync(sqlForTempTableInsert, null, sqlTransaction, timeoutSeconds);
            }

            // Write records to be updated into the temporary table using SqlBulkCopy.
            async Task WriteToTempTableAsync(SqlConnection sqlConnection, SqlTransaction? sqlTransaction, int timeoutSeconds)
            {
                using var sqlBulkCopy = new SqlBulkCopy(sqlConnection, SqlBulkCopyOptions.KeepIdentity, sqlTransaction);
                sqlBulkCopy.DestinationTableName = tempTableName;
                sqlBulkCopy.BatchSize = BulkOperationBatchSize;
                sqlBulkCopy.BulkCopyTimeout = timeoutSeconds;
                foreach (var property in keyAndUpdatableProperties)
                {
                    sqlBulkCopy.ColumnMappings.Add(property, property);
                }
                using var reader = ObjectReader.Create(entitiesToUpdate, keyAndUpdatableProperties);
                await sqlBulkCopy.WriteToServerAsync(reader);
            }

            // Create a clustered index on the temporary table.
            async Task CreateIndexAsync(SqlConnection sqlConnection, SqlTransaction? sqlTransaction, int timeoutSeconds)
            {
                sql = $"CREATE CLUSTERED INDEX [{clusteredIndexName}] ON [{tempTableName}] ( [{EntityIdFieldName}] ASC );";
                returnVal = await sqlConnection.ExecuteAsync(sql, null, sqlTransaction, timeoutSeconds);
            }

            // Perform the actual update of records in the destination table.
            async Task UpdateDestinationTableAsync(SqlConnection sqlConnection, SqlTransaction? sqlTransaction, int timeoutSeconds)
            {
                updatedRecordCount = await sqlConnection.ExecuteAsync(sqlForDestinationTableUpdate, null, sqlTransaction, timeoutSeconds);
            }

            // Drop the temporary table.
            async Task DropTempTableAsync(SqlConnection sqlConnection, SqlTransaction? sqlTransaction, int timeoutSeconds)
            {
                sql = $"DROP TABLE [{tempTableName}];";
                returnVal = await sqlConnection.ExecuteAsync(sql, null, sqlTransaction, timeoutSeconds);
            }

            if (useStandaloneDbConnection == false)
            {
                // Obtain the unit of work's database connection and transaction, and run each step in an execution of its own of the command timeout and retry policy wrap.
                var sqlConnection = sqlContext.GetSqlConnection();
                var sqlTransaction = sqlContext.GetSqlTransaction();
                await ExecuteEachStepAsync<SqlConnection, SqlTransaction>(bulkUpdateAsyncDatabaseCommandTimeoutAndRetryPolicyWrap, sqlConnection, sqlTransaction, [CreateTempTableAsync, WriteToTempTableAsync, CreateIndexAsync, UpdateDestinationTableAsync, DropTempTableAsync]);
            }
            else
            {
                // Run all of the steps in each attempt, on a standalone database connection of the attempt's own, with no transaction spanning them (a commit's timeout would be the connection's Connect Timeout, not the attempt's): each statement commits on its own, and the bulk copy into the temporary table, without a transaction, commits each batch as it goes. A timeout can break the connection it happened on, so a retry has to open a new one, and the temporary table lives in the session of the attempt that created it, so the whole sequence has to run again, starting with the defensive drop of a leftover temporary table. The update can be repeated: it sets the same values again.
                await ExecuteStepsOnStandaloneConnectionAsync<SqlConnection, SqlTransaction>(bulkUpdateAsyncDatabaseCommandTimeoutAndRetryPolicyWrap, sqlContext.GetStandaloneSqlConnectionAsync, false, () => updatedRecordCount = 0, [DropLeftoverTempTableAsync, CreateTempTableAsync, WriteToTempTableAsync, CreateIndexAsync, UpdateDestinationTableAsync, DropTempTableAsync]);
            }

            // Verify that all records were updated or throw an exception.
            if (updatedRecordCount != entitiesToUpdate.Count())
            {
                throw new Exception($"Only {updatedRecordCount} of the {entitiesToUpdate.Count()} target records were bulk-updated in the {destinationTableName} table. Database transaction will be rolled-back.");
            }
        }

        /// <summary>
        /// Closes and disposes the <paramref name="connection"/>, a standalone database connection, after disposing the <paramref name="transaction"/> begun on it, if any, which rolls the transaction back unless it was committed. A failure to do any of these is swallowed, so that it never hides the exception, if any, with which the work on the connection ended; each is attempted even if the one before it failed.
        /// </summary>
        /// <param name="connection">The standalone database connection to close and dispose.</param>
        /// <param name="transaction">The transaction begun on the <paramref name="connection"/>, if any.</param>
        /// <returns></returns>
        static async Task CloseStandaloneConnectionAsync(DbConnection connection, DbTransaction? transaction)
        {
            if (transaction != null)
            {
                try
                {
                    await transaction.DisposeAsync();
                }
                catch
                {
                    // Swallowed: see the summary.
                }
            }
            try
            {
                await connection.CloseAsync();
            }
            catch
            {
                // Swallowed: see the summary.
            }
            try
            {
                await connection.DisposeAsync();
            }
            catch
            {
                // Swallowed: see the summary.
            }
        }

        /// <summary>
        /// Runs each of the <paramref name="steps"/> of a bulk operation, in order, in an execution of its own of the <paramref name="policyWrap"/>, on a unit of work's <paramref name="connection"/> and <paramref name="transaction"/>. Within an execution of the transaction policy, the wrap attempts each step once, and the transaction policy owns its retries (see <see cref="DatabaseResilienceHelper.CreateAsyncPolicyWrapForDatabaseCommandTimeoutAndRetry{TException}(int, int, Logger)"/>).
        /// </summary>
        /// <typeparam name="TConnection">The type of the database connection.</typeparam>
        /// <typeparam name="TTransaction">The type of the database transaction.</typeparam>
        /// <param name="policyWrap">The database command timeout and retry policy wrap through which to run each step.</param>
        /// <param name="connection">The unit of work's database connection.</param>
        /// <param name="transaction">The unit of work's database transaction, or <c>null</c> for a step that doesn't take it.</param>
        /// <param name="steps">The steps, each of which takes the connection, the transaction and the timeout, in seconds, of the current attempt.</param>
        /// <returns></returns>
        static async Task ExecuteEachStepAsync<TConnection, TTransaction>(AsyncPolicyWrap policyWrap, TConnection connection, TTransaction? transaction, IReadOnlyList<Func<TConnection, TTransaction?, int, Task>> steps) where TConnection : DbConnection where TTransaction : DbTransaction
        {
            foreach (var step in steps)
            {
                await policyWrap.ExecuteAsync(async pollyContext =>
                {
                    var timeoutTimeSpan = (TimeSpan)pollyContext[DatabaseResilienceHelper.PollyContextKeyRetryAttemptTimeoutTimeSpan];
                    var timeoutSeconds = (int)timeoutTimeSpan.TotalSeconds;

                    await step(connection, transaction, timeoutSeconds);
                }, DatabaseResilienceHelper.CreateDatabaseCommandContext(true));
            }
        }

        /// <summary>
        /// Runs all of the <paramref name="steps"/> of a bulk operation, in order, in each attempt of one execution of the <paramref name="policyWrap"/>, on a standalone database connection that the attempt opens with <paramref name="openStandaloneConnectionAsync"/> and closes when it ends, whether it succeeds or fails (<see cref="CloseStandaloneConnectionAsync(DbConnection, DbTransaction?)"/>). If <paramref name="useTransaction"/> is <c>true</c>, the attempt runs the steps in a transaction of its own on that connection and commits it after the last step, so an attempt that fails before then commits nothing; otherwise each statement commits on its own, and a SQL Server bulk copy commits each of its batches.
        /// <para>
        /// A step that times out ends the attempt, and the wrap retries the whole sequence, with a longer timeout, on a new connection: a timeout can break the connection it happened on (a PostgreSQL COPY's does), and what the steps before it set up, such as a temporary table, lives in that connection's session. A failure to open the connection (<see cref="DatabaseConnectionException"/>) is kept out of the wrap, which would retry it as a command timeout if it reports a timeout: the attempt keeps it and returns, and it is rethrown, unchanged, as soon as the execution ends - before the caller can look at what the steps did - so that the caller's transaction policy retries it as it retries any other failure to open a connection.
        /// </para>
        /// </summary>
        /// <typeparam name="TConnection">The type of the database connection.</typeparam>
        /// <typeparam name="TTransaction">The type of the database transaction.</typeparam>
        /// <param name="policyWrap">The database command timeout and retry policy wrap through which to run the steps.</param>
        /// <param name="openStandaloneConnectionAsync">Opens a standalone database connection.</param>
        /// <param name="useTransaction">Whether each attempt runs the steps in a transaction of its own.</param>
        /// <param name="beforeEachAttempt">OPTIONAL: Run at the start of each attempt, before the steps, so that a count kept by the steps starts over.</param>
        /// <param name="steps">The steps, each of which takes the connection, the attempt's transaction, if any, and the timeout, in seconds, of the attempt.</param>
        /// <returns></returns>
        static async Task ExecuteStepsOnStandaloneConnectionAsync<TConnection, TTransaction>(AsyncPolicyWrap policyWrap, Func<Task<TConnection>> openStandaloneConnectionAsync, bool useTransaction, Action? beforeEachAttempt, IReadOnlyList<Func<TConnection, TTransaction?, int, Task>> steps) where TConnection : DbConnection where TTransaction : DbTransaction
        {
            ExceptionDispatchInfo? openFailure = null;

            await policyWrap.ExecuteAsync(async pollyContext =>
            {
                var timeoutTimeSpan = (TimeSpan)pollyContext[DatabaseResilienceHelper.PollyContextKeyRetryAttemptTimeoutTimeSpan];
                var timeoutSeconds = (int)timeoutTimeSpan.TotalSeconds;

                // Open the attempt's own connection. A failure to open it is kept for the caller, not retried here.
                TConnection connection;
                try
                {
                    connection = await openStandaloneConnectionAsync();
                }
                catch (DatabaseConnectionException databaseConnectionException)
                {
                    openFailure = ExceptionDispatchInfo.Capture(databaseConnectionException);
                    return;
                }

                TTransaction? transaction = null;
                try
                {
                    beforeEachAttempt?.Invoke();
                    if (useTransaction)
                    {
                        transaction = (TTransaction)await connection.BeginTransactionAsync();
                    }
                    foreach (var step in steps)
                    {
                        await step(connection, transaction, timeoutSeconds);
                    }
                    if (transaction != null)
                    {
                        await transaction.CommitAsync();
                    }
                }
                finally
                {
                    // Close the attempt's connection, after rolling back its transaction, if any, unless it was committed.
                    await CloseStandaloneConnectionAsync(connection, transaction);
                }
            }, DatabaseResilienceHelper.CreateDatabaseCommandContext(false));

            // Rethrow a failure to open the connection, if any, before the caller looks at what the steps did.
            openFailure?.Throw();
        }

        /// <summary>
        /// Returns the <see cref="NpgsqlDbType"/> associated with the specified <paramref name="type"/>.
        /// </summary>
        /// <param name="type">The .NET <see cref="Type"/> for which the mapped <see cref="NpgsqlDbType"/> is to be returned.</param>
        /// <returns></returns>
        /// <exception cref="NotSupportedException">Thrown if no mapping has been defined for the <paramref name="type"/>.</exception>
        private NpgsqlDbType GetNpgsqlDbType(Type type)
        {
            Type underlyingType = Nullable.GetUnderlyingType(type);
            if (underlyingType != null)
            {
                // If it's a nullable type, get the underlying type
                type = underlyingType;
            }

            if (type == typeof(int))
            {
                return NpgsqlDbType.Integer;
            }
            else if (type == typeof(short))
            {
                return NpgsqlDbType.Smallint;
            }
            else if (type == typeof(long))
            {
                return NpgsqlDbType.Bigint;
            }
            else if (type == typeof(decimal))
            {
                return NpgsqlDbType.Numeric;
            }
            else if (type == typeof(float))
            {
                // Map float to Real for PostgreSQL.
                return NpgsqlDbType.Real; 
            }
            else if (type == typeof(double))
            {
                return NpgsqlDbType.Double;
            }
            else if (type == typeof(string))
            {
                return NpgsqlDbType.Text;
            }
            else if (type == typeof(char))
            {
                return NpgsqlDbType.Char;
            }
            else if (type == typeof(bool))
            {
                return NpgsqlDbType.Boolean;
            }
            else if (type == typeof(byte))
            {
                return NpgsqlDbType.Smallint;
            }
            else if (type == typeof(byte[]))
            {
                return NpgsqlDbType.Bytea;
            }
            else if (type == typeof(DateTime))
            {
                return NpgsqlDbType.Timestamp;
            }
            else if (type == typeof(TimeSpan))
            {
                return NpgsqlDbType.Interval;
            }
            else if (type == typeof(Guid))
            {
                return NpgsqlDbType.Uuid;
            }
            // Add more type mappings as needed.

            throw new NotSupportedException($"No {nameof(NpgsqlDbType)} mapping was found for .NET {nameof(Type)} {type.Name}.");
        }

        /// <inheritdoc/>
        public async Task PersistEntitiesToDatabaseAsync(IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> adapterContext, IEnumerable<T> entitiesToPersist, CancellationTokenSource cancellationTokenSource, Logging.LogLevel logLevel, bool logPersistenceOperationDetails = true, bool useStandaloneDbConnection = false)
        {
            await PersistEntitiesToDatabaseAsync(adapterContext, entitiesToPersist, cancellationTokenSource, logLevel, logPersistenceOperationDetails, adapterContext, useStandaloneDbConnection);
        }

        /// <summary>
        /// Persists the <paramref name="entitiesToPersist"/> to database.
        /// </summary>
        /// <param name="context">The <see cref="IConnectionContext"/> to use.</param>
        /// <param name="entitiesToPersist">The list of entities to be persisted to database.</param>
        /// <param name="cancellationTokenSource">The <see cref="CancellationTokenSource"/>.</param>
        /// <param name="logLevel">The <see cref="LogLevel"/> to apply to the log message.</param>
        /// <param name="logPersistenceOperationDetails">Indicates whether to log the details of the persistence operation (i.e. number of records inserted/updated, etc.)</param>
        /// <param name="adapterContext">The <see cref="AdapterDatabaseUnitOfWorkContext"/> to use.</param>
        /// <param name="useStandaloneDbConnection">USE WITH EXTREME CAUTION! Should be set to <c>false</c> except when there is a specific need to operate outside of a <see cref="UnitOfWork"/> or database transaction and where doing so would not lead to any data integrity issues.</param>
        /// <returns></returns>
        async Task PersistEntitiesToDatabaseAsync(IConnectionContext context, IEnumerable<T> entitiesToPersist, CancellationTokenSource cancellationTokenSource, Logging.LogLevel logLevel, bool logPersistenceOperationDetails = true, IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>? adapterContext = null, bool useStandaloneDbConnection = false)
        {
            // One of the IGenericDatabaseUnitOfWorkContext implementations must be provided or a standalone DB connection must be used.
            if (adapterContext == null && useStandaloneDbConnection == false)
            {
                throw new ArgumentException($"Null values was provided to the '{nameof(adapterContext)}' property and the '{nameof(useStandaloneDbConnection)}' property was set to false. A value must be provided for one of the the '{nameof(adapterContext)}' property, or '{nameof(useStandaloneDbConnection)}' must be set to true.");
            }

            if (entitiesToPersist.Any())
            {
                string databaseTableName = "";
                long bulkInsertedEntityCount = 0;
                long bulkUpdatedEntityCount = 0;
                long bulkDeletedEntityCount = 0;
                long insertedEntityCount = 0;
                long updatedEntityCount = 0;
                long deletedEntityCount = 0;
                DateTime startTimeUTC;
                DateTime endTimeUTC;
                TimeSpan elapsedTime;
                TimeSpan totalTimeForBulkInserts = new();
                TimeSpan totalTimeForBulkUpdates = new();
                TimeSpan totalTimeForBulkDeletes = new();
                TimeSpan totalTimeForInserts = new();
                TimeSpan totalTimeForUpdates = new();
                TimeSpan totalTimeForDeletes = new();

                // Get the name of the database table.
                if (entitiesToPersist.Any())
                {
                    databaseTableName = entitiesToPersist.First().DatabaseTableName;
                }

                // Determine the database type.
                var providerType = ConnectionInfo.DataAccessProviderType.NullValue;
                if (adapterContext != null)
                {
                    providerType = adapterContext.ProviderType;
                }

                // If PostgreSQL is the database type and the minimum number of entities for bulk operations is met, re-route to the bulk insert/update/delete method. For all other database types or if the entity count threshold is not met, process everything normally. OServiceTracking must also use regular CRUD operations since it has no actual GeotabId column and bulk update logic uses GeotabId.
                if (providerType == ConnectionInfo.DataAccessProviderType.PostgreSQL && entitiesToPersist.Count() >= MinimumEntityCountForBulkOperations && typeParameterType != typeof(DbOServiceTracking))
                {
                    var entitiesToBulkDelete = new List<T>();
                    var entitiesToBulkInsert = new List<T>();
                    var entitiesToBulkUpdate = new List<T>();
                    foreach (var entityToPersist in entitiesToPersist)
                    {
                        switch (entityToPersist.DatabaseWriteOperationType)
                        {
                            case Common.DatabaseWriteOperationType.None:
                                // Nothing to do with this entity.
                                break;
                            case Common.DatabaseWriteOperationType.Insert:
                                entitiesToBulkInsert.Add(entityToPersist);
                                break;
                            case Common.DatabaseWriteOperationType.Update:
                                entitiesToBulkUpdate.Add(entityToPersist);
                                break;
                            case Common.DatabaseWriteOperationType.Delete:
                                entitiesToBulkDelete.Add(entityToPersist);
                                break;
                            default:
                                throw new NotSupportedException($"The {entityToPersist.DatabaseWriteOperationType} DatabaseWriteOperationType is not supported by this method.");
                        }
                    }

                    // Bulk Insert.
                    bulkInsertedEntityCount = entitiesToBulkInsert.Count;
                    if (entitiesToBulkInsert.Any())
                    {
                        startTimeUTC = DateTime.UtcNow;
                        await BulkInsertPostgreSQLAsync(adapterContext, entitiesToBulkInsert, databaseTableName, useStandaloneDbConnection);
                        endTimeUTC = DateTime.UtcNow;
                        totalTimeForBulkInserts = endTimeUTC.Subtract(startTimeUTC);
                    }

                    // Bulk Update.
                    bulkUpdatedEntityCount = entitiesToBulkUpdate.Count;
                    if (entitiesToBulkUpdate.Any())
                    {
                        startTimeUTC = DateTime.UtcNow;
                        await BulkUpdatePostgreSQLAsync(adapterContext, entitiesToBulkUpdate, databaseTableName, useStandaloneDbConnection);
                        endTimeUTC = DateTime.UtcNow;
                        totalTimeForBulkUpdates = endTimeUTC.Subtract(startTimeUTC);
                    }

                    // Bulk Delete.
                    bulkDeletedEntityCount = entitiesToBulkDelete.Count;
                    if (entitiesToBulkDelete.Any())
                    {
                        startTimeUTC = DateTime.UtcNow;
                        await BulkDeletePostgreSQLAsync(adapterContext, entitiesToBulkDelete, databaseTableName, useStandaloneDbConnection);
                        endTimeUTC = DateTime.UtcNow;
                        totalTimeForBulkDeletes = endTimeUTC.Subtract(startTimeUTC);
                    }
                }
                // If SQL Server is the database type and the minimum number of entities for bulk operations is met, re-route to the bulk insert/update/delete method. For all other database types or if the entity count threshold is not met, process everything normally. OServiceTracking must also use regular CRUD operations since it has no actual GeotabId column and bulk update logic uses GeotabId.
                else if (providerType == ConnectionInfo.DataAccessProviderType.SQLServer && entitiesToPersist.Count() >= MinimumEntityCountForBulkOperations && typeParameterType != typeof(DbOServiceTracking))
                {
                    var entitiesToBulkDelete = new List<T>();
                    var entitiesToBulkInsert = new List<T>();
                    var entitiesToBulkUpdate = new List<T>();
                    foreach (var entityToPersist in entitiesToPersist)
                    {
                        switch (entityToPersist.DatabaseWriteOperationType)
                        {
                            case Common.DatabaseWriteOperationType.None:
                                // Nothing to do with this entity.
                                break;
                            case Common.DatabaseWriteOperationType.Insert:
                                entitiesToBulkInsert.Add(entityToPersist);
                                break;
                            case Common.DatabaseWriteOperationType.Update:
                                entitiesToBulkUpdate.Add(entityToPersist);
                                break;
                            case Common.DatabaseWriteOperationType.Delete:
                                entitiesToBulkDelete.Add(entityToPersist);
                                break;
                            default:
                                throw new NotSupportedException($"The {entityToPersist.DatabaseWriteOperationType} DatabaseWriteOperationType is not supported by this method.");
                        }
                    }

                    // Bulk Insert.
                    bulkInsertedEntityCount = entitiesToBulkInsert.Count;
                    if (entitiesToBulkInsert.Any())
                    {
                        startTimeUTC = DateTime.UtcNow;
                        await BulkInsertSqlServerAsync(adapterContext, entitiesToBulkInsert, databaseTableName, useStandaloneDbConnection);
                        endTimeUTC = DateTime.UtcNow;
                        totalTimeForBulkInserts = endTimeUTC.Subtract(startTimeUTC);
                    }

                    // Bulk Update.
                    bulkUpdatedEntityCount = entitiesToBulkUpdate.Count;
                    if (entitiesToBulkUpdate.Any())
                    {
                        startTimeUTC = DateTime.UtcNow;
                        await BulkUpdateSqlServerAsync(adapterContext, entitiesToBulkUpdate, databaseTableName, useStandaloneDbConnection);
                        endTimeUTC = DateTime.UtcNow;
                        totalTimeForBulkUpdates = endTimeUTC.Subtract(startTimeUTC);
                    }

                    // Bulk Delete.
                    bulkDeletedEntityCount = entitiesToBulkDelete.Count;
                    if (entitiesToBulkDelete.Any())
                    {
                        startTimeUTC = DateTime.UtcNow;
                        await BulkDeleteSqlServerAsync(adapterContext, entitiesToBulkDelete, databaseTableName, useStandaloneDbConnection);
                        endTimeUTC = DateTime.UtcNow;
                        totalTimeForBulkDeletes = endTimeUTC.Subtract(startTimeUTC);
                    }
                }
                else
                {
                    // Normal processing of entities if not using bulk processing.
                    var entityRepo = new BaseRepository<T>(context);

                    // Persist all of the entities:
                    foreach (var entityToPersist in entitiesToPersist)
                    {
                        if (entityToPersist.DatabaseWriteOperationType == Common.DatabaseWriteOperationType.None)
                        {
                            // Nothing to do with this entity. 
                            continue;
                        }

                        startTimeUTC = DateTime.UtcNow;
                        switch (entityToPersist.DatabaseWriteOperationType)
                        {
                            case Common.DatabaseWriteOperationType.Insert:
                                await entityRepo.InsertAsync(entityToPersist, cancellationTokenSource, useStandaloneDbConnection, adapterContext);
                                endTimeUTC = DateTime.UtcNow;
                                elapsedTime = endTimeUTC.Subtract(startTimeUTC);
                                totalTimeForInserts = totalTimeForInserts.Add(elapsedTime);
                                insertedEntityCount++;
                                break;
                            case Common.DatabaseWriteOperationType.Update:
                                await entityRepo.UpdateAsync(entityToPersist, cancellationTokenSource, useStandaloneDbConnection, adapterContext);
                                endTimeUTC = DateTime.UtcNow;
                                elapsedTime = endTimeUTC.Subtract(startTimeUTC);
                                totalTimeForUpdates = totalTimeForUpdates.Add(elapsedTime);
                                updatedEntityCount++;
                                break;
                            case Common.DatabaseWriteOperationType.Delete:
                                await entityRepo.DeleteAsync(entityToPersist, cancellationTokenSource, useStandaloneDbConnection, adapterContext);
                                endTimeUTC = DateTime.UtcNow;
                                elapsedTime = endTimeUTC.Subtract(startTimeUTC);
                                totalTimeForDeletes = totalTimeForDeletes.Add(elapsedTime);
                                deletedEntityCount++;
                                break;
                            default:
                                throw new NotSupportedException($"The {entityToPersist.DatabaseWriteOperationType} DatabaseWriteOperationType is not supported by this method.");
                        }
                        entityToPersist.DatabaseWriteOperationType = Common.DatabaseWriteOperationType.None;
                    }
                }

                // Log details of the persistence operation(s): 
                if (logPersistenceOperationDetails == true)
                {
                    if (bulkInsertedEntityCount > 0)
                    {
                        entityPersistenceLogger.LogPersistenceOperationDetails(Common.DatabaseWriteOperationType.BulkInsert, bulkInsertedEntityCount, context.Database, databaseTableName, totalTimeForBulkInserts, logLevel);
                    }
                    if (bulkUpdatedEntityCount > 0)
                    {
                        entityPersistenceLogger.LogPersistenceOperationDetails(Common.DatabaseWriteOperationType.BulkUpdate, bulkUpdatedEntityCount, context.Database, databaseTableName, totalTimeForBulkUpdates, logLevel);
                    }
                    if (bulkDeletedEntityCount > 0)
                    {
                        entityPersistenceLogger.LogPersistenceOperationDetails(Common.DatabaseWriteOperationType.BulkDelete, bulkDeletedEntityCount, context.Database, databaseTableName, totalTimeForBulkDeletes, logLevel);
                    }
                    if (insertedEntityCount > 0)
                    {
                        entityPersistenceLogger.LogPersistenceOperationDetails(Common.DatabaseWriteOperationType.Insert, insertedEntityCount, context.Database, databaseTableName, totalTimeForInserts, logLevel);
                    }
                    if (updatedEntityCount > 0)
                    {
                        entityPersistenceLogger.LogPersistenceOperationDetails(Common.DatabaseWriteOperationType.Update, updatedEntityCount, context.Database, databaseTableName, totalTimeForUpdates, logLevel);
                    }
                    if (deletedEntityCount > 0)
                    {
                        entityPersistenceLogger.LogPersistenceOperationDetails(Common.DatabaseWriteOperationType.Delete, deletedEntityCount, context.Database, databaseTableName, totalTimeForDeletes, logLevel);
                    }
                }
            }
        }
    }
}
