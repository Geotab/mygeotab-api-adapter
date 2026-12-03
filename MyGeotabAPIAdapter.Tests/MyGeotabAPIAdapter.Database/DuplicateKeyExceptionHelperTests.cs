using MyGeotabAPIAdapter.Database;
using Npgsql;
using System;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// <see cref="DuplicateKeyExceptionHelper"/> classifies a duplicate key by the database's error code, wherever the
    /// exception is nested, and never by message text. SQL Server's <c>SqlException</c> can't be built in a unit test; the
    /// opt-in database tests check its error numbers on a real server.
    /// </summary>
    public class DuplicateKeyExceptionHelperTests
    {
        static PostgresException UniqueViolation() => new("duplicate key value violates unique constraint \"PK_LogRecords2\"", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation, constraintName: "PK_LogRecords2");

        static PostgresException ForeignKeyViolation() => new("insert or update on table \"LogRecords2\" violates foreign key constraint \"FK_LogRecords2_Devices2\"", "ERROR", "ERROR", PostgresErrorCodes.ForeignKeyViolation, constraintName: "FK_LogRecords2_Devices2");

        [Fact]
        public void IsDuplicateKeyViolationException_PostgreSqlUniqueViolation_IsTrue()
        {
            Assert.True(DuplicateKeyExceptionHelper.IsDuplicateKeyViolationException(UniqueViolation()));
        }

        [Fact]
        public void IsDuplicateKeyViolationException_PostgreSqlForeignKeyViolation_IsFalse()
        {
            Assert.False(DuplicateKeyExceptionHelper.IsDuplicateKeyViolationException(ForeignKeyViolation()));
        }

        [Fact]
        public void IsDuplicateKeyViolationException_AUniqueViolationNestedInAnotherException_IsTrue()
        {
            Assert.True(DuplicateKeyExceptionHelper.IsDuplicateKeyViolationException(new InvalidOperationException("The write failed.", UniqueViolation())));
        }

        [Fact]
        public void IsDuplicateKeyViolationException_AUniqueViolationInAnAggregateException_IsTrue()
        {
            Assert.True(DuplicateKeyExceptionHelper.IsDuplicateKeyViolationException(new AggregateException(new InvalidOperationException("Another failure."), UniqueViolation())));
        }

        [Fact]
        public void IsDuplicateKeyViolationException_SqlServersMessageTextOnAPlainException_IsFalse()
        {
            var exception = new Exception("Violation of PRIMARY KEY constraint 'PK_LogRecords2'. Cannot insert duplicate key in object 'dbo.LogRecords2'. The duplicate key value is (1, 2026-10-22 00:00:00.0000000).");

            Assert.False(DuplicateKeyExceptionHelper.IsDuplicateKeyViolationException(exception));
        }

        [Fact]
        public void IsDuplicateKeyViolationException_Null_IsFalse()
        {
            Assert.False(DuplicateKeyExceptionHelper.IsDuplicateKeyViolationException(null));
        }
    }
}
