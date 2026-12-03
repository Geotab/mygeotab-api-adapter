using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Exceptions;
using Npgsql;
using System;
using System.Data.Common;
using System.IO;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// <see cref="DatabaseResilienceHelper.ClassifyMaintenanceStatementFailure(Exception)"/>: which failures of a Level 2
    /// maintenance statement are the one index's (the run goes on), which are a lock timeout (the run passes over the table),
    /// and which end the run. Each case is built as the statement fails: a PostgresException or NpgsqlException, bare and
    /// wrapped as <see cref="BaseRepository{T}"/> wraps what a command throws. SQL Server's SqlException can't be constructed,
    /// so a <see cref="DbException"/> test double stands in for the rules that don't need its error numbers; the database test
    /// <see cref="DatabaseResilienceHelperMaintenanceFailureDatabaseTests"/> checks those with real SqlExceptions.
    /// <para>
    /// <see cref="DatabaseResilienceHelper.ClassifyLevel1TableStatementFailure(Exception)"/>, which Level 1 uses for its table
    /// statements, differs only in the timeouts other than a lock timeout, which it calls the table's
    /// (<see cref="MaintenanceStatementFailureScope.ThisTableTimedOut"/>); the tests for it follow the general ones.
    /// </para>
    /// </summary>
    public class DatabaseResilienceHelperMaintenanceFailureTests
    {
        /// <summary>
        /// A provider's exception for a statement the database refused, standing in for SqlClient's SqlException.
        /// </summary>
        sealed class TestDbException(string message) : DbException(message)
        {
        }

        static PostgresException PostgresError(string sqlState) => new($"a PostgreSQL error {sqlState}", "ERROR", "ERROR", sqlState);

        /// <summary>
        /// <paramref name="inner"/> as <see cref="BaseRepository{T}"/> rethrows what a command throws.
        /// </summary>
        static Exception AsBaseRepositoryThrowsIt(Exception inner) => inner is OperationCanceledException
            ? new DatabaseConnectionException("Database operation did not complete within the allowed time of 30 seconds.", inner)
            : new DatabaseConnectionException("Exception encountered while attempting database operation.", inner);

        static void AssertClassifiedBareAndWrapped(Exception bare, MaintenanceStatementFailureScope expected)
        {
            Assert.Equal(expected, DatabaseResilienceHelper.ClassifyMaintenanceStatementFailure(bare));
            Assert.Equal(expected, DatabaseResilienceHelper.ClassifyMaintenanceStatementFailure(AsBaseRepositoryThrowsIt(bare)));
        }

        /// <summary>
        /// PostgreSQL errors on the statement: a missing permission (42501), an error raised by an index expression (P0001) and
        /// a deadlock that outlasted the retries (40P01) are the one index's; a lock timeout (55P03) is the table's; a statement
        /// timeout or cancel (57014), the server ending the session (57P01), the database starting up (57P03), insufficient
        /// resources (53100 disk full, 53200 out of memory), an I/O error (58030), an internal error (XX000), a read-only
        /// transaction (25006), a lost connection (08006), an idle-in-transaction session timeout (25P03) and a transaction timeout (25P04, PostgreSQL 17 and later) end the run.
        /// </summary>
        [Theory]
        [InlineData("42501", MaintenanceStatementFailureScope.ThisObject)]
        [InlineData("P0001", MaintenanceStatementFailureScope.ThisObject)]
        [InlineData("40P01", MaintenanceStatementFailureScope.ThisObject)]
        [InlineData("55P03", MaintenanceStatementFailureScope.ThisTableLocked)]
        [InlineData("57014", MaintenanceStatementFailureScope.RunEnding)]
        [InlineData("57P01", MaintenanceStatementFailureScope.RunEnding)]
        [InlineData("57P03", MaintenanceStatementFailureScope.RunEnding)]
        [InlineData("53100", MaintenanceStatementFailureScope.RunEnding)]
        [InlineData("53200", MaintenanceStatementFailureScope.RunEnding)]
        [InlineData("58030", MaintenanceStatementFailureScope.RunEnding)]
        [InlineData("XX000", MaintenanceStatementFailureScope.RunEnding)]
        [InlineData("25006", MaintenanceStatementFailureScope.RunEnding)]
        [InlineData("08006", MaintenanceStatementFailureScope.RunEnding)]
        [InlineData("25P03", MaintenanceStatementFailureScope.RunEnding)]
        [InlineData("25P04", MaintenanceStatementFailureScope.RunEnding)]
        public void APostgresException_IsClassifiedByItsSqlState_BareAndWrapped(string sqlState, MaintenanceStatementFailureScope expected)
        {
            AssertClassifiedBareAndWrapped(PostgresError(sqlState), expected);
        }

        /// <summary>
        /// A PostgreSQL refusal whose message contains "timeout" - here a missing permission (42501) on an index named
        /// IX_SessionTimeouts - is still the one index's: a PostgresException is classified by its SQLSTATE, and its message,
        /// the database's, is not read for a timeout.
        /// </summary>
        [Fact]
        public void APostgresExceptionWhoseMessageNamesAnObjectContainingTimeout_IsTheIndexs_BareAndWrapped()
        {
            var refusal = new PostgresException("must be owner of index IX_SessionTimeouts", "ERROR", "ERROR", PostgresErrorCodes.InsufficientPrivilege);
            Assert.Contains(DatabaseResilienceHelper.TimeoutString, refusal.Message.ToLowerInvariant());

            AssertClassifiedBareAndWrapped(refusal, MaintenanceStatementFailureScope.ThisObject);
        }

        /// <summary>
        /// Npgsql's client-side failures end the run: a lost connection (an inner IOException) and its own timeout (an inner
        /// TimeoutException).
        /// </summary>
        [Fact]
        public void AnNpgsqlExceptionThatIsNotAPostgresException_EndsTheRun_BareAndWrapped()
        {
            AssertClassifiedBareAndWrapped(new NpgsqlException("Exception while reading from stream", new IOException("Unable to read data from the transport connection.")), MaintenanceStatementFailureScope.RunEnding);
            AssertClassifiedBareAndWrapped(new NpgsqlException("Exception while reading from stream", new TimeoutException("Timeout during reading attempt")), MaintenanceStatementFailureScope.RunEnding);
        }

        /// <summary>
        /// A cancellation anywhere in the chain ends the run, even beside or around an error that would otherwise be the one
        /// index's: bare, as <see cref="BaseRepository{T}"/> wraps it, wrapping a refusal, and among an AggregateException's.
        /// </summary>
        [Fact]
        public void ACancellationAnywhereInTheChain_EndsTheRun()
        {
            AssertClassifiedBareAndWrapped(new OperationCanceledException(), MaintenanceStatementFailureScope.RunEnding);
            AssertClassifiedBareAndWrapped(new OperationCanceledException("cancelled", PostgresError("P0001")), MaintenanceStatementFailureScope.RunEnding);
            AssertClassifiedBareAndWrapped(new AggregateException(PostgresError("P0001"), new OperationCanceledException()), MaintenanceStatementFailureScope.RunEnding);
            AssertClassifiedBareAndWrapped(new AggregateException(new DatabaseConnectionException("outer", PostgresError("55P03")), new OperationCanceledException()), MaintenanceStatementFailureScope.RunEnding);
        }

        /// <summary>
        /// An exception that isn't the database's ends the run, bare and wrapped: a bug, or the statement builders' check of
        /// an identifier.
        /// </summary>
        [Fact]
        public void APlainException_EndsTheRun_BareAndWrapped()
        {
            AssertClassifiedBareAndWrapped(new Exception("The schema name 'x' and/or index name 'y' are not valid identifiers for a database object."), MaintenanceStatementFailureScope.RunEnding);
            AssertClassifiedBareAndWrapped(new InvalidOperationException("A failure that is not the database's."), MaintenanceStatementFailureScope.RunEnding);
        }

        /// <summary>
        /// The adapter's unreachable-database exception, and a failure the transaction policy marked after exhausting its
        /// timeout retries, end the run even around an error that would otherwise be the one index's.
        /// </summary>
        [Fact]
        public void AnUnreachableDatabase_OrExhaustedTimeoutRetries_EndTheRun()
        {
            AssertClassifiedBareAndWrapped(new AdapterDatabaseConnectionException("The adapter database could not be reached.", PostgresError("P0001")), MaintenanceStatementFailureScope.RunEnding);
            var exhausted = PostgresError("P0001");
            exhausted.Data[DatabaseResilienceHelper.TimeoutRetriesExhaustedDataKey] = true;
            AssertClassifiedBareAndWrapped(exhausted, MaintenanceStatementFailureScope.RunEnding);
        }

        /// <summary>
        /// A provider's refusal that matches no run-ending rule is the one index's; one reporting a connection-level failure,
        /// as the retry policies recognise it, or a timeout other than by a lock-timeout code, ends the run.
        /// </summary>
        [Theory]
        [InlineData("The operation can't be performed because a resumable index operation is paused on this index.", MaintenanceStatementFailureScope.ThisObject)]
        [InlineData("Filegroup 'FG' is read-only.", MaintenanceStatementFailureScope.ThisObject)]
        [InlineData("A transport-level error has occurred when receiving results from the server.", MaintenanceStatementFailureScope.RunEnding)]
        [InlineData("The connection is busy with results for another command.", MaintenanceStatementFailureScope.RunEnding)]
        [InlineData("A command is already in progress: REINDEX", MaintenanceStatementFailureScope.RunEnding)]
        [InlineData("An exception occurred while attempting to get an open database connection.", MaintenanceStatementFailureScope.RunEnding)]
        [InlineData("An exception occurred while attempting to get an open PostgreSQL database connection.", MaintenanceStatementFailureScope.RunEnding)]
        [InlineData("An exception occurred while attempting to get an open SQL Server database connection.", MaintenanceStatementFailureScope.RunEnding)]
        [InlineData("Execution Timeout Expired. The timeout period elapsed prior to completion of the operation.", MaintenanceStatementFailureScope.RunEnding)]
        public void AProvidersRefusal_IsTheIndexs_UnlessARunEndingRuleMatches(string message, MaintenanceStatementFailureScope expected)
        {
            AssertClassifiedBareAndWrapped(new TestDbException(message), expected);
        }

        // ---- ClassifyLevel1TableStatementFailure ----

        static void AssertLevel1ClassifiedBareAndWrapped(Exception bare, MaintenanceStatementFailureScope expected)
        {
            Assert.Equal(expected, DatabaseResilienceHelper.ClassifyLevel1TableStatementFailure(bare));
            Assert.Equal(expected, DatabaseResilienceHelper.ClassifyLevel1TableStatementFailure(AsBaseRepositoryThrowsIt(bare)));
        }

        static NpgsqlException NpgsqlCommandTimeout() => new("Exception while reading from stream", new TimeoutException("Timeout during reading attempt"));

        /// <summary>
        /// The Level 1 classifier on PostgreSQL errors: a statement timeout or cancel (57014) and a transaction timeout (25P04,
        /// PostgreSQL 17 and later) are the table's timeouts; everything else is classified as the general classifier
        /// classifies it - the rest of class 57 (the server ending the session, 57P01; another process's crash, 57P02; the
        /// database starting up, 57P03; an idle session timeout, 57P05), insufficient resources, an I/O error, an internal
        /// error, a read-only transaction, a lost connection and an idle-in-transaction timeout still end the run, a lock
        /// timeout is the table's lock timeout, and a refusal is the one table's.
        /// </summary>
        [Theory]
        [InlineData("42501", MaintenanceStatementFailureScope.ThisObject)]
        [InlineData("P0001", MaintenanceStatementFailureScope.ThisObject)]
        [InlineData("40P01", MaintenanceStatementFailureScope.ThisObject)]
        [InlineData("55P03", MaintenanceStatementFailureScope.ThisTableLocked)]
        [InlineData("57014", MaintenanceStatementFailureScope.ThisTableTimedOut)]
        [InlineData("25P04", MaintenanceStatementFailureScope.ThisTableTimedOut)]
        [InlineData("57P01", MaintenanceStatementFailureScope.RunEnding)]
        [InlineData("57P02", MaintenanceStatementFailureScope.RunEnding)]
        [InlineData("57P03", MaintenanceStatementFailureScope.RunEnding)]
        [InlineData("57P05", MaintenanceStatementFailureScope.RunEnding)]
        [InlineData("53100", MaintenanceStatementFailureScope.RunEnding)]
        [InlineData("53200", MaintenanceStatementFailureScope.RunEnding)]
        [InlineData("58030", MaintenanceStatementFailureScope.RunEnding)]
        [InlineData("XX000", MaintenanceStatementFailureScope.RunEnding)]
        [InlineData("25006", MaintenanceStatementFailureScope.RunEnding)]
        [InlineData("08006", MaintenanceStatementFailureScope.RunEnding)]
        [InlineData("25P03", MaintenanceStatementFailureScope.RunEnding)]
        public void Level1_APostgresException_IsClassifiedByItsSqlState_BareAndWrapped(string sqlState, MaintenanceStatementFailureScope expected)
        {
            AssertLevel1ClassifiedBareAndWrapped(PostgresError(sqlState), expected);
        }

        /// <summary>
        /// For the Level 1 classifier, Npgsql's own command timeout (an inner TimeoutException) is the table's timeout, while a
        /// connection Npgsql lost (an inner IOException) still ends the run.
        /// </summary>
        [Fact]
        public void Level1_AnNpgsqlCommandTimeout_IsTheTables_ButALostConnectionEndsTheRun()
        {
            AssertLevel1ClassifiedBareAndWrapped(NpgsqlCommandTimeout(), MaintenanceStatementFailureScope.ThisTableTimedOut);
            AssertLevel1ClassifiedBareAndWrapped(new NpgsqlException("Exception while reading from stream", new IOException("Unable to read data from the transport connection.")), MaintenanceStatementFailureScope.RunEnding);
        }

        /// <summary>
        /// For the Level 1 classifier, a provider's failure whose message reports a command timeout - SqlClient's "Execution
        /// Timeout Expired", here on a stand-in, since its SqlException can't be constructed - is the table's timeout; one
        /// reporting a connection-level failure still ends the run, and one matching no rule is the one table's.
        /// </summary>
        [Theory]
        [InlineData("Execution Timeout Expired. The timeout period elapsed prior to completion of the operation.", MaintenanceStatementFailureScope.ThisTableTimedOut)]
        [InlineData("Filegroup 'FG' is read-only.", MaintenanceStatementFailureScope.ThisObject)]
        [InlineData("A transport-level error has occurred when receiving results from the server.", MaintenanceStatementFailureScope.RunEnding)]
        [InlineData("The connection is busy with results for another command.", MaintenanceStatementFailureScope.RunEnding)]
        [InlineData("An exception occurred while attempting to get an open PostgreSQL database connection.", MaintenanceStatementFailureScope.RunEnding)]
        [InlineData("An exception occurred while attempting to get an open SQL Server database connection.", MaintenanceStatementFailureScope.RunEnding)]
        public void Level1_AProvidersFailure_IsClassifiedByItsMessage(string message, MaintenanceStatementFailureScope expected)
        {
            AssertLevel1ClassifiedBareAndWrapped(new TestDbException(message), expected);
        }

        /// <summary>
        /// For the Level 1 classifier, a refusal whose message contains "timeout" is still the one table's: a PostgresException
        /// is classified by its SQLSTATE, not its message.
        /// </summary>
        [Fact]
        public void Level1_APostgresExceptionWhoseMessageNamesAnObjectContainingTimeout_IsTheTables()
        {
            AssertLevel1ClassifiedBareAndWrapped(new PostgresException("must be owner of table SessionTimeouts", "ERROR", "ERROR", PostgresErrorCodes.InsufficientPrivilege), MaintenanceStatementFailureScope.ThisObject);
        }

        /// <summary>
        /// For the Level 1 classifier, a cancellation, the adapter's unreachable-database exception, a failure marked after
        /// exhausting the timeout retries, and an exception that isn't the database's, each around or beside a timeout, still
        /// end the run: the rules that end a run come before the timeout rule.
        /// </summary>
        [Fact]
        public void Level1_AStopAnUnreachableDatabaseOrExhaustedRetries_AroundATimeout_EndTheRun()
        {
            AssertLevel1ClassifiedBareAndWrapped(new OperationCanceledException("cancelled", PostgresError("57014")), MaintenanceStatementFailureScope.RunEnding);
            AssertLevel1ClassifiedBareAndWrapped(new AggregateException(NpgsqlCommandTimeout(), new OperationCanceledException()), MaintenanceStatementFailureScope.RunEnding);
            AssertLevel1ClassifiedBareAndWrapped(new AdapterDatabaseConnectionException("The adapter database could not be reached.", PostgresError("57014")), MaintenanceStatementFailureScope.RunEnding);
            var exhausted = PostgresError("57014");
            exhausted.Data[DatabaseResilienceHelper.TimeoutRetriesExhaustedDataKey] = true;
            AssertLevel1ClassifiedBareAndWrapped(exhausted, MaintenanceStatementFailureScope.RunEnding);
            AssertLevel1ClassifiedBareAndWrapped(new InvalidOperationException("A failure that is not the database's.", new TimeoutException("A timeout that is not the database's.")), MaintenanceStatementFailureScope.RunEnding);
            AssertLevel1ClassifiedBareAndWrapped(new AggregateException(PostgresError("57014"), PostgresError("57P01")), MaintenanceStatementFailureScope.RunEnding);
        }

        /// <summary>
        /// Guard. The general classifier, which Level 2 uses, never calls a timeout the table's: a 57014, a 25P04, Npgsql's own
        /// command timeout and SqlClient's "Execution Timeout Expired" all still end the run.
        /// </summary>
        [Fact]
        public void TheGeneralClassifier_StillEndsTheRunOnEveryTimeout()
        {
            AssertClassifiedBareAndWrapped(PostgresError("57014"), MaintenanceStatementFailureScope.RunEnding);
            AssertClassifiedBareAndWrapped(PostgresError("25P04"), MaintenanceStatementFailureScope.RunEnding);
            AssertClassifiedBareAndWrapped(NpgsqlCommandTimeout(), MaintenanceStatementFailureScope.RunEnding);
            AssertClassifiedBareAndWrapped(new TestDbException("Execution Timeout Expired. The timeout period elapsed prior to completion of the operation."), MaintenanceStatementFailureScope.RunEnding);
        }

        /// <summary>
        /// Npgsql's command timeout as the single-attempt repository delivers it: its command retry policy rethrows the
        /// TimeoutException inside the NpgsqlException alone, and <see cref="BaseRepository{T}"/> wraps that in a
        /// <see cref="DatabaseConnectionException"/>. The Level 1 classifier calls it the table's timeout; a TimeoutException
        /// with no such wrapper, or wrapped in anything else, is not the database's and still ends the run; and the rules after
        /// the first still apply to it: a cancellation, an unreachable database or a failure to open a connection around it
        /// still ends the run.
        /// </summary>
        [Fact]
        public void Level1_ATimeoutExceptionAsTheRepositoryDeliversIt_IsTheTables_OtherwiseItEndsTheRun()
        {
            static TimeoutException NpgsqlsTimeout() => new("Timeout during reading attempt");
            static Exception AsTheRepositoryDeliversIt() => new DatabaseConnectionException("Exception encountered while attempting database operation.", NpgsqlsTimeout());

            Assert.Equal(MaintenanceStatementFailureScope.ThisTableTimedOut, DatabaseResilienceHelper.ClassifyLevel1TableStatementFailure(AsTheRepositoryDeliversIt()));
            Assert.Equal(MaintenanceStatementFailureScope.RunEnding, DatabaseResilienceHelper.ClassifyLevel1TableStatementFailure(NpgsqlsTimeout()));
            Assert.Equal(MaintenanceStatementFailureScope.RunEnding, DatabaseResilienceHelper.ClassifyLevel1TableStatementFailure(new InvalidOperationException("A failure that is not the database's.", NpgsqlsTimeout())));
            Assert.Equal(MaintenanceStatementFailureScope.RunEnding, DatabaseResilienceHelper.ClassifyLevel1TableStatementFailure(new OperationCanceledException("cancelled", AsTheRepositoryDeliversIt())));
            Assert.Equal(MaintenanceStatementFailureScope.RunEnding, DatabaseResilienceHelper.ClassifyLevel1TableStatementFailure(new AdapterDatabaseConnectionException("The adapter database could not be reached.", AsTheRepositoryDeliversIt())));
            Assert.Equal(MaintenanceStatementFailureScope.RunEnding, DatabaseResilienceHelper.ClassifyLevel1TableStatementFailure(
                new DatabaseConnectionException("An exception occurred while attempting to get an open PostgreSQL database connection.", NpgsqlsTimeout())));
        }

        /// <summary>
        /// Guard. The general classifier, which Level 2 uses, still ends the run on a TimeoutException, however it is
        /// delivered: as the repository delivers Npgsql's command timeout, bare, and wrapped in anything else.
        /// </summary>
        [Fact]
        public void TheGeneralClassifier_StillEndsTheRunOnATimeoutException()
        {
            Assert.Equal(MaintenanceStatementFailureScope.RunEnding, DatabaseResilienceHelper.ClassifyMaintenanceStatementFailure(new DatabaseConnectionException("Exception encountered while attempting database operation.", new TimeoutException("Timeout during reading attempt"))));
            Assert.Equal(MaintenanceStatementFailureScope.RunEnding, DatabaseResilienceHelper.ClassifyMaintenanceStatementFailure(new TimeoutException("Timeout during reading attempt")));
            Assert.Equal(MaintenanceStatementFailureScope.RunEnding, DatabaseResilienceHelper.ClassifyMaintenanceStatementFailure(new InvalidOperationException("A failure that is not the database's.", new TimeoutException("Timeout during reading attempt"))));
        }

        /// <summary>
        /// For the Level 1 classifier, the repository's shape of Npgsql's command timeout is the table's timeout by that shape,
        /// not by its message: a TimeoutException whose message has neither "timeout" nor "time out" in it, inside the
        /// repository's wrapper, is still ThisTableTimedOut. The general classifier still ends the run on it.
        /// </summary>
        [Fact]
        public void Level1_TheRepositorysTimeoutShape_IsTheTables_WhateverItsMessage()
        {
            var failure = new DatabaseConnectionException("Exception encountered while attempting database operation.", new TimeoutException("Delai de lecture depasse"));
            Assert.DoesNotContain(DatabaseResilienceHelper.TimeoutString, failure.InnerException.Message.ToLowerInvariant());
            Assert.DoesNotContain(DatabaseResilienceHelper.TimeoutString2, failure.InnerException.Message.ToLowerInvariant());

            Assert.Equal(MaintenanceStatementFailureScope.ThisTableTimedOut, DatabaseResilienceHelper.ClassifyLevel1TableStatementFailure(failure));
            Assert.Equal(MaintenanceStatementFailureScope.RunEnding, DatabaseResilienceHelper.ClassifyMaintenanceStatementFailure(failure));
        }
    }
}
