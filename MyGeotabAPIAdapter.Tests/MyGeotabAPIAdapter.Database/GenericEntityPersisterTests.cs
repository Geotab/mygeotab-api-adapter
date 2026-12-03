using Moq;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.EntityPersisters;
using MyGeotabAPIAdapter.Database.Models;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// What <see cref="GenericEntityPersister{T}"/> does when a write fails: with its caller's <see cref="CancellationTokenSource"/>,
    /// and with a standalone connection that can't be opened. The context is a mock whose bulk or standalone connection can't
    /// be opened, so no database is needed. <see cref="DatabaseRetryPathDatabaseTests"/> runs a failed write's retry against
    /// real databases, and <see cref="StandaloneBulkWriteDatabaseTests"/> a standalone bulk write's.
    /// </summary>
    public class GenericEntityPersisterTests
    {
        [Theory]
        [InlineData(ConnectionInfo.DataAccessProviderType.PostgreSQL)]
        [InlineData(ConnectionInfo.DataAccessProviderType.SQLServer)]
        public async Task AFailedWrite_LeavesTheCallersCancellationTokenSourceUncancelled(ConnectionInfo.DataAccessProviderType providerType)
        {
            // A service creates one token source per iteration, outside its transaction retry policy, and passes it to each
            // repository and persister call of the iteration. A repository throws OperationCanceledException once that source
            // is cancelled, so a source cancelled by a failed write would fail the retry of the write's own action, and every
            // later database call of the iteration.
            var context = new Mock<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>();
            context.SetupGet(c => c.ProviderType).Returns(providerType);
            context.SetupGet(c => c.TimeoutSecondsForDatabaseTasks).Returns(30);
            context.Setup(c => c.GetNpgsqlConnection()).Throws(new SimulatedFailureException("The bulk connection could not be opened."));
            context.Setup(c => c.GetSqlConnection()).Throws(new SimulatedFailureException("The bulk connection could not be opened."));
            var persister = new GenericEntityPersister<DbStgDevice2>(new EntityPersistenceLogger());
            var stagedDevice = new DbStgDevice2
            {
                id = 990000001,
                GeotabId = "bT1",
                DeviceType = "GO9",
                Name = "Test device 1",
                EntityStatus = 1,
                RecordLastChangedUtc = DateTime.UtcNow,
                DatabaseWriteOperationType = Common.DatabaseWriteOperationType.Insert
            };
            using var cancellationTokenSource = new CancellationTokenSource();

            await Assert.ThrowsAsync<SimulatedFailureException>(() => persister.PersistEntitiesToDatabaseAsync(context.Object, new List<DbStgDevice2> { stagedDevice }, cancellationTokenSource, Logging.LogLevel.Debug));

            Assert.False(cancellationTokenSource.IsCancellationRequested, "The failed write cancelled its caller's token source.");
        }

        [Theory]
        [InlineData(ConnectionInfo.DataAccessProviderType.PostgreSQL, Common.DatabaseWriteOperationType.Insert)]
        [InlineData(ConnectionInfo.DataAccessProviderType.PostgreSQL, Common.DatabaseWriteOperationType.Update)]
        [InlineData(ConnectionInfo.DataAccessProviderType.PostgreSQL, Common.DatabaseWriteOperationType.Delete)]
        [InlineData(ConnectionInfo.DataAccessProviderType.SQLServer, Common.DatabaseWriteOperationType.Insert)]
        [InlineData(ConnectionInfo.DataAccessProviderType.SQLServer, Common.DatabaseWriteOperationType.Update)]
        [InlineData(ConnectionInfo.DataAccessProviderType.SQLServer, Common.DatabaseWriteOperationType.Delete)]
        public async Task AStandaloneBulkWriteWhoseConnectionCanNotBeOpened_ThrowsTheOpenFailure_AfterOneOpen(ConnectionInfo.DataAccessProviderType providerType, Common.DatabaseWriteOperationType writeOperationType)
        {
            // A standalone bulk write opens its connection inside the command timeout and retry policy wrap, which retries any
            // failure that reports a timeout. A failure to open the connection is not a command timeout, so the wrap must not
            // retry it - a connect timeout reports a timeout too - and the caller must get that failure, not the record count
            // check's, which would find no record written: the caller's transaction policy retries a failure to open a connection.
            var openFailure = new DatabaseConnectionException("An exception occurred while attempting to get an open database connection.", new TimeoutException("Timeout during connection attempt"));
            var context = new Mock<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>();
            context.SetupGet(c => c.ProviderType).Returns(providerType);
            context.SetupGet(c => c.TimeoutSecondsForDatabaseTasks).Returns(30);
            context.Setup(c => c.GetStandaloneNpgsqlConnectionAsync()).ThrowsAsync(openFailure);
            context.Setup(c => c.GetStandaloneSqlConnectionAsync()).ThrowsAsync(openFailure);
            var persister = new GenericEntityPersister<DbStgDevice2>(new EntityPersistenceLogger());
            var stagedDevice = new DbStgDevice2
            {
                id = 990000001,
                GeotabId = "bT1",
                DeviceType = "GO9",
                Name = "Test device 1",
                EntityStatus = 1,
                RecordLastChangedUtc = DateTime.UtcNow,
                DatabaseWriteOperationType = writeOperationType
            };
            using var cancellationTokenSource = new CancellationTokenSource();

            var thrown = await Assert.ThrowsAsync<DatabaseConnectionException>(() => persister.PersistEntitiesToDatabaseAsync(context.Object, new List<DbStgDevice2> { stagedDevice }, cancellationTokenSource, Logging.LogLevel.Debug, true, useStandaloneDbConnection: true));

            Assert.Same(openFailure, thrown);
            if (providerType == ConnectionInfo.DataAccessProviderType.PostgreSQL)
            {
                context.Verify(c => c.GetStandaloneNpgsqlConnectionAsync(), Times.Once());
            }
            else
            {
                context.Verify(c => c.GetStandaloneSqlConnectionAsync(), Times.Once());
            }
        }
    }
}
