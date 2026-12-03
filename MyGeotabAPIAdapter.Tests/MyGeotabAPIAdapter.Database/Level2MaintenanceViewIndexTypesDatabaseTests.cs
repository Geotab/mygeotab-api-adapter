using Dapper;
using Npgsql;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The PostgreSQL Level 2 maintenance view, <c>public."vwStatsForLevel2DBMaintenance"</c>, can be read when public holds
    /// an index that pgstattuple can't measure. pgstattuple reads B-tree, hash and GiST indexes and raises an error ("index
    /// ... is not supported") for every other access method: BRIN, GIN, SP-GiST and any extension's. The adapter creates
    /// none, but a customer may add one to an adapter table (a BRIN index on a large table's date column, say), and the view
    /// measured every index that isn't a B-tree, so one such index failed every read of the view, and so every Level 2 run.
    /// The view now lists only valid B-tree indexes, the only kind the adapter creates: pgstattuple can also fail on a hash
    /// or GiST index on PostgreSQL minor releases before November 2025 (an empty page, which a hash index gains as it grows).
    /// <para>
    /// The test adds a BRIN, a GIN, an SP-GiST, a GiST, a hash and a B-tree index to an adapter table, reads the view, and
    /// requires the read to succeed, the B-tree to be listed and the other five to be left out. Everything happens in one
    /// transaction, which is rolled back.
    /// </para>
    /// <para>
    /// Opt-in: set MYGEOTABAPIADAPTER_TEST_POSTGRESQL_CONNECTIONSTRING to a scratch adapter database (a cumulative install or
    /// one upgraded to 5.3.0.0 or later) with the pgstattuple extension usable by the login; without it, the test is skipped.
    /// It runs in <see cref="GcapDatabaseTestCollection"/>, alone, because other tests in it write to the table it indexes,
    /// and creating an index blocks writes to the table until the transaction ends.
    /// </para>
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public class Level2MaintenanceViewIndexTypesDatabaseTests
    {
        const int CommandTimeoutSeconds = 120;
        const string Table = "ExceptionEvents2PendingRules";

        // One index of each access method, on the table's timestamp column; the name ends in the access method's name.
        static readonly (string Name, string Definition)[] TestIndexes =
        {
            ("ix_l2indextypes_brin", $@"CREATE INDEX ix_l2indextypes_brin ON public.""{Table}"" USING brin (""RecordLastChangedUtc"");"),
            ("ix_l2indextypes_gin", $@"CREATE INDEX ix_l2indextypes_gin ON public.""{Table}"" USING gin ((ARRAY[""RecordLastChangedUtc""]));"),
            ("ix_l2indextypes_spgist", $@"CREATE INDEX ix_l2indextypes_spgist ON public.""{Table}"" USING spgist (tsrange(""RecordLastChangedUtc"", ""RecordLastChangedUtc"", '[]'));"),
            ("ix_l2indextypes_gist", $@"CREATE INDEX ix_l2indextypes_gist ON public.""{Table}"" USING gist (tsrange(""RecordLastChangedUtc"", ""RecordLastChangedUtc"", '[]'));"),
            ("ix_l2indextypes_hash", $@"CREATE INDEX ix_l2indextypes_hash ON public.""{Table}"" USING hash (""RecordLastChangedUtc"");"),
            ("ix_l2indextypes_btree", $@"CREATE INDEX ix_l2indextypes_btree ON public.""{Table}"" USING btree (""RecordLastChangedUtc"");"),
        };
        static readonly string[] LeftOut = { "ix_l2indextypes_brin", "ix_l2indextypes_gin", "ix_l2indextypes_spgist", "ix_l2indextypes_gist", "ix_l2indextypes_hash" };
        const string Listed = "ix_l2indextypes_btree";

        sealed class ViewRow
        {
            public string IndexName { get; set; }
            public bool? IndexBloatRatioMeasured { get; set; }
        }

        [Fact]
        public async Task PostgreSql_TheLevel2MaintenanceView_ReadsWithIndexesPgstattupleCannotMeasure_AndLeavesThemOut()
        {
            var connectionString = UnitOfWorkPartialCommitDatabaseTests.ConnectionStringOrSkip("PostgreSQL");
            var cancellationToken = TestContext.Current.CancellationToken;
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

            foreach (var index in TestIndexes)
            {
                await connection.ExecuteAsync(new CommandDefinition(index.Definition, transaction: transaction, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken));
            }
            // The indexes exist, each with the access method its name says, so that a pass doesn't rest on an index that
            // wasn't made.
            var accessMethods = (await connection.QueryAsync<(string IndexName, string AccessMethod)>(new CommandDefinition(@"
SELECT ic.relname, am.amname
FROM pg_catalog.pg_class ic JOIN pg_catalog.pg_am am ON am.oid = ic.relam
WHERE ic.relnamespace = 'public'::regnamespace AND ic.relname LIKE 'ix\_l2indextypes\_%';",
                transaction: transaction, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken))).ToArray();
            Assert.Equal(TestIndexes.Length, accessMethods.Length);
            Assert.All(accessMethods, index => Assert.EndsWith("_" + index.AccessMethod, index.IndexName));

            // The transaction is rolled back when it is disposed, after a failed read too.
            ViewRow[] rows;
            try
            {
                rows = (await connection.QueryAsync<ViewRow>(new CommandDefinition(
                    @"SELECT ""IndexName"", ""IndexBloatRatioMeasured"" FROM public.""vwStatsForLevel2DBMaintenance"";",
                    transaction: transaction, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken))).ToArray();
            }
            catch (PostgresException exception)
            {
                Assert.Fail($"Reading vwStatsForLevel2DBMaintenance with BRIN, GIN, SP-GiST, GiST and hash indexes in public failed ({exception.SqlState}: {exception.MessageText}), so every Level 2 run on this database would fail.");
                return;
            }
            await transaction.RollbackAsync(cancellationToken);

            // The B-tree is listed, so that a view listing nothing would not pass.
            var listed = rows.Select(row => row.IndexName).ToHashSet();
            Assert.True(listed.Contains(Listed), $"vwStatsForLevel2DBMaintenance does not list {Listed}, a valid B-tree index.");
            var leftOutListed = LeftOut.Where(listed.Contains).ToArray();
            Assert.True(leftOutListed.Length == 0,
                $"vwStatsForLevel2DBMaintenance lists {string.Join(", ", leftOutListed)}; it must list only valid B-tree indexes.");
        }
    }
}
