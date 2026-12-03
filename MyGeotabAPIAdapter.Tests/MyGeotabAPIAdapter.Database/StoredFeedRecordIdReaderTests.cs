using Microsoft.Data.SqlClient;
using Moq;
using MyGeotabAPIAdapter.Database.DataAccess;
using Npgsql;
using NpgsqlTypes;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The commands <see cref="StoredFeedRecordIdReader"/> runs, built without a database: their text for each engine and
    /// table, their typed parameters, and how a batch's records are cut into commands. The opt-in database tests run them.
    /// </summary>
    public class StoredFeedRecordIdReaderTests
    {
        static readonly DateTime Start = new(2026, 10, 22, 12, 0, 0, DateTimeKind.Utc);

        static List<(long Id, DateTime DateTime)> LongRecords(int count) => Enumerable.Range(0, count).Select(index => ((long)(1000 + index), Start.AddSeconds(index))).ToList();

        static NpgsqlCommand PostgreSqlCommand<TId>(StoredFeedRecordTable table, IReadOnlyList<(TId Id, DateTime DateTime)> chunk) where TId : struct, IEquatable<TId>
        {
            var command = new NpgsqlCommand();
            StoredFeedRecordIdReader.PopulateCommand(command, null, DataAccessProviderType.PostgreSQL, table, chunk, 45);
            return command;
        }

        static SqlCommand SqlServerCommand<TId>(StoredFeedRecordTable table, IReadOnlyList<(TId Id, DateTime DateTime)> chunk) where TId : struct, IEquatable<TId>
        {
            var command = new SqlCommand();
            StoredFeedRecordIdReader.PopulateCommand(command, null, DataAccessProviderType.SQLServer, table, chunk, 45);
            return command;
        }

        static IReadOnlyList<(TId Id, DateTime DateTime)> TwoRecords<TId>(TId first, TId second) => new List<(TId Id, DateTime DateTime)> { (first, Start), (second, Start.AddMinutes(5)) };

        static void PopulateFor(StoredFeedRecordTable table, DbCommandKind kind, out string commandText)
        {
            var guidTable = table is StoredFeedRecordTable.AuditLogs2 or StoredFeedRecordTable.BinaryData2;
            System.Data.Common.DbCommand command = kind == DbCommandKind.PostgreSql ? new NpgsqlCommand() : new SqlCommand();
            var providerType = kind == DbCommandKind.PostgreSql ? DataAccessProviderType.PostgreSQL : DataAccessProviderType.SQLServer;
            if (guidTable)
            {
                StoredFeedRecordIdReader.PopulateCommand(command, null, providerType, table, TwoRecords(Guid.NewGuid(), Guid.NewGuid()), 45);
            }
            else
            {
                StoredFeedRecordIdReader.PopulateCommand(command, null, providerType, table, TwoRecords(1L, 2L), 45);
            }
            commandText = command.CommandText;
        }

        enum DbCommandKind { PostgreSql, SqlServer }

        /// <summary>
        /// On PostgreSQL, every table is read by id within the records' DateTime range: the primary key holds DateTime, and
        /// the range lets the partitions outside it be skipped.
        /// </summary>
        [Theory]
        [InlineData(StoredFeedRecordTable.FaultData2, "FaultData2")]
        [InlineData(StoredFeedRecordTable.StatusData2, "StatusData2")]
        [InlineData(StoredFeedRecordTable.LogRecords2, "LogRecords2")]
        [InlineData(StoredFeedRecordTable.AuditLogs2, "AuditLogs2")]
        [InlineData(StoredFeedRecordTable.BinaryData2, "BinaryData2")]
        public void PopulateCommand_PostgreSql_ReadsTheIdsWithinTheRecordsDateTimeRange(StoredFeedRecordTable table, string tableName)
        {
            PopulateFor(table, DbCommandKind.PostgreSql, out var commandText);

            Assert.Equal($"SELECT \"id\" FROM \"{tableName}\" WHERE \"id\" = ANY(@Ids) AND \"DateTime\" >= @DateTimeFrom AND \"DateTime\" <= @DateTimeTo;", commandText);
        }

        /// <summary>
        /// On SQL Server, the tables with a unique index on id are read by id alone, which also finds a row stored under the
        /// same id at another DateTime (the index's own duplicate key); the two without one are read as on PostgreSQL.
        /// </summary>
        [Theory]
        [InlineData(StoredFeedRecordTable.FaultData2, "SELECT [id] FROM [FaultData2] WHERE [id] IN (@Id0, @Id1);")]
        [InlineData(StoredFeedRecordTable.StatusData2, "SELECT [id] FROM [StatusData2] WHERE [id] IN (@Id0, @Id1);")]
        [InlineData(StoredFeedRecordTable.LogRecords2, "SELECT [id] FROM [LogRecords2] WHERE [id] IN (@Id0, @Id1);")]
        [InlineData(StoredFeedRecordTable.AuditLogs2, "SELECT [id] FROM [AuditLogs2] WHERE [id] IN (@Id0, @Id1) AND [DateTime] >= @DateTimeFrom AND [DateTime] <= @DateTimeTo;")]
        [InlineData(StoredFeedRecordTable.BinaryData2, "SELECT [id] FROM [BinaryData2] WHERE [id] IN (@Id0, @Id1) AND [DateTime] >= @DateTimeFrom AND [DateTime] <= @DateTimeTo;")]
        public void PopulateCommand_SqlServer_ReadsByIdAlone_OrWithinTheRange_ForTheTablesWithoutAUniqueIdIndex(StoredFeedRecordTable table, string expectedCommandText)
        {
            PopulateFor(table, DbCommandKind.SqlServer, out var commandText);

            Assert.Equal(expectedCommandText, commandText);
        }

        [Fact]
        public void PopulateCommand_PostgreSql_BindsTheIdsAsABigintArray_AndTheRangeAsTimestampsWidenedByAMillisecond()
        {
            var command = PostgreSqlCommand(StoredFeedRecordTable.FaultData2, TwoRecords(7L, 9L));

            var ids = command.Parameters["Ids"];
            Assert.Equal(NpgsqlDbType.Array | NpgsqlDbType.Bigint, ids.NpgsqlDbType);
            Assert.Equal(new long[] { 7, 9 }, (long[])ids.Value);
            var from = command.Parameters["DateTimeFrom"];
            var to = command.Parameters["DateTimeTo"];
            Assert.Equal(NpgsqlDbType.Timestamp, from.NpgsqlDbType);
            Assert.Equal(NpgsqlDbType.Timestamp, to.NpgsqlDbType);
            Assert.Equal(Start.AddMilliseconds(-1).Ticks, ((DateTime)from.Value).Ticks);
            Assert.Equal(Start.AddMinutes(5).AddMilliseconds(1).Ticks, ((DateTime)to.Value).Ticks);
            // timestamp without time zone: a UTC value would be sent as timestamptz and compared through the session's time zone.
            Assert.Equal(DateTimeKind.Unspecified, ((DateTime)from.Value).Kind);
            Assert.Equal(DateTimeKind.Unspecified, ((DateTime)to.Value).Kind);
            Assert.Equal(45, command.CommandTimeout);
        }

        [Fact]
        public void PopulateCommand_PostgreSql_BindsGuidIdsAsAUuidArray()
        {
            var first = Guid.NewGuid();
            var second = Guid.NewGuid();

            var command = PostgreSqlCommand(StoredFeedRecordTable.AuditLogs2, TwoRecords(first, second));

            var ids = command.Parameters["Ids"];
            Assert.Equal(NpgsqlDbType.Array | NpgsqlDbType.Uuid, ids.NpgsqlDbType);
            Assert.Equal(new[] { first, second }, (Guid[])ids.Value);
        }

        [Fact]
        public void PopulateCommand_SqlServer_BindsEachIdAsABigInt_WithNoRange_ForATableWithAUniqueIdIndex()
        {
            var command = SqlServerCommand(StoredFeedRecordTable.LogRecords2, TwoRecords(7L, 9L));

            Assert.Equal(new[] { "@Id0", "@Id1" }, command.Parameters.Cast<SqlParameter>().Select(parameter => parameter.ParameterName));
            Assert.All(command.Parameters.Cast<SqlParameter>(), parameter => Assert.Equal(SqlDbType.BigInt, parameter.SqlDbType));
            Assert.Equal(new object[] { 7L, 9L }, command.Parameters.Cast<SqlParameter>().Select(parameter => parameter.Value));
            Assert.Equal(45, command.CommandTimeout);
        }

        [Fact]
        public void PopulateCommand_SqlServer_BindsGuidIdsAsUniqueIdentifiers_AndTheRangeAsDateTime2sWidenedByAMillisecond()
        {
            var first = Guid.NewGuid();
            var second = Guid.NewGuid();

            var command = SqlServerCommand(StoredFeedRecordTable.BinaryData2, TwoRecords(first, second));

            Assert.Equal(SqlDbType.UniqueIdentifier, command.Parameters["@Id0"].SqlDbType);
            Assert.Equal(first, command.Parameters["@Id0"].Value);
            Assert.Equal(second, command.Parameters["@Id1"].Value);
            var from = command.Parameters["@DateTimeFrom"];
            var to = command.Parameters["@DateTimeTo"];
            Assert.Equal(SqlDbType.DateTime2, from.SqlDbType);
            Assert.Equal(SqlDbType.DateTime2, to.SqlDbType);
            Assert.Equal(Start.AddMilliseconds(-1).Ticks, ((DateTime)from.Value).Ticks);
            Assert.Equal(Start.AddMinutes(5).AddMilliseconds(1).Ticks, ((DateTime)to.Value).Ticks);
        }

        [Fact]
        public void PopulateCommand_BindsEachIdOnce()
        {
            var records = new List<(long Id, DateTime DateTime)> { (7, Start), (7, Start.AddMinutes(1)), (9, Start) };

            Assert.Equal(new long[] { 7, 9 }, (long[])PostgreSqlCommand(StoredFeedRecordTable.FaultData2, records).Parameters["Ids"].Value);
            Assert.Equal(2, SqlServerCommand(StoredFeedRecordTable.FaultData2, records).Parameters.Count);
        }

        /// <summary>
        /// A record at the least or the greatest DateTime (a LogRecord can be mapped with DateTime.MinValue) doesn't take
        /// the widened range out of DateTime's bounds.
        /// </summary>
        [Fact]
        public void PopulateCommand_TheRangeIsClampedToDateTimesBounds()
        {
            var records = new List<(long Id, DateTime DateTime)> { (7, DateTime.MinValue), (9, DateTime.MaxValue) };

            var command = PostgreSqlCommand(StoredFeedRecordTable.LogRecords2, records);

            Assert.Equal(DateTime.MinValue.Ticks, ((DateTime)command.Parameters["DateTimeFrom"].Value).Ticks);
            Assert.Equal(DateTime.MaxValue.Ticks, ((DateTime)command.Parameters["DateTimeTo"].Value).Ticks);
        }

        [Theory]
        [InlineData(1, 1)]
        [InlineData(1000, 1)]
        [InlineData(1001, 2)]
        [InlineData(2500, 3)]
        public void Chunk_CutsTheRecordsIntoCommandsOfAtMostAThousand(int recordCount, int expectedChunkCount)
        {
            var chunks = StoredFeedRecordIdReader.Chunk(LongRecords(recordCount));

            Assert.Equal(expectedChunkCount, chunks.Count);
            Assert.All(chunks, chunk => Assert.InRange(chunk.Count, 1, StoredFeedRecordIdReader.ChunkSize));
            Assert.Equal(recordCount, chunks.Sum(chunk => chunk.Count));
        }

        /// <summary>
        /// The records are cut in DateTime order, so that each command covers a narrow range.
        /// </summary>
        [Fact]
        public void Chunk_OrdersTheRecordsByDateTime()
        {
            var records = LongRecords(1001);
            records.Reverse();

            var chunks = StoredFeedRecordIdReader.Chunk(records);

            Assert.Equal(Start, chunks[0][0].DateTime);
            Assert.Equal(Start.AddSeconds(999), chunks[0][^1].DateTime);
            Assert.Equal(Start.AddSeconds(1000), Assert.Single(chunks[1]).DateTime);
        }

        [Fact]
        public void RequireIdType_AnIdTypeThatIsNotTheTables_Throws()
        {
            Assert.Throws<ArgumentException>(() => StoredFeedRecordIdReader.RequireIdType<long>(StoredFeedRecordTable.AuditLogs2));
            Assert.Throws<ArgumentException>(() => StoredFeedRecordIdReader.RequireIdType<Guid>(StoredFeedRecordTable.FaultData2));
            StoredFeedRecordIdReader.RequireIdType<long>(StoredFeedRecordTable.LogRecords2);
            StoredFeedRecordIdReader.RequireIdType<Guid>(StoredFeedRecordTable.BinaryData2);
        }

        [Fact]
        public async Task GetStoredIdsAsync_AnIdTypeThatIsNotTheTables_ThrowsBeforeUsingTheContext()
        {
            var context = new Mock<IDatabaseUnitOfWorkContext>(MockBehavior.Strict);

            await Assert.ThrowsAsync<ArgumentException>(() => new StoredFeedRecordIdReader().GetStoredIdsAsync(context.Object, StoredFeedRecordTable.BinaryData2, LongRecords(2), TestContext.Current.CancellationToken));
        }

        [Fact]
        public async Task GetStoredIdsAsync_NoRecords_ReturnsNone_WithoutUsingTheContext()
        {
            var context = new Mock<IDatabaseUnitOfWorkContext>(MockBehavior.Strict);

            var storedIds = await new StoredFeedRecordIdReader().GetStoredIdsAsync(context.Object, StoredFeedRecordTable.LogRecords2, new List<(long Id, DateTime DateTime)>(), TestContext.Current.CancellationToken);

            Assert.Empty(storedIds);
        }
    }
}
