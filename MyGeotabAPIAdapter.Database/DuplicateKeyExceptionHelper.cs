using Microsoft.Data.SqlClient;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.Enums;
using Npgsql;
using System;
using System.Linq;

namespace MyGeotabAPIAdapter.Database
{
    /// <summary>
    /// Helper class with methods relating to duplicate key exceptions (PostgreSQL and SQL Server supported), classified by error code, never by message text.
    /// </summary>
    public static class DuplicateKeyExceptionHelper
    {
        /// <summary>
        /// Indicates whether the <paramref name="exception"/>, or an exception nested within it, is a duplicate key violation: PostgreSQL's unique_violation (SQLSTATE 23505), or SQL Server's error 2627 (a PRIMARY KEY or UNIQUE constraint) or 2601 (a unique index).
        /// </summary>
        /// <param name="exception">The exception to check.</param>
        /// <returns><c>true</c> if the exception indicates a duplicate key violation; otherwise, <c>false</c>.</returns>
        public static bool IsDuplicateKeyViolationException(Exception exception)
        {
            foreach (var nestedException in UnitOfWork.ExceptionAndNestedExceptions(exception))
            {
                if (nestedException is PostgresException pgException && pgException.SqlState == PostgresErrorCodes.UniqueViolation)
                {
                    return true;
                }
                if (nestedException is SqlException sqlException && sqlException.Errors.Cast<SqlError>().Any(error => error.Number == SqlServerErrorCodes.UniqueConstraintViolation || error.Number == SqlServerErrorCodes.UniqueIndexViolation))
                {
                    return true;
                }
            }
            return false;
        }
    }
}
