using Dapper;
using Npgsql;
using System.Linq;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Tests.DIGPartitionTestDatabase;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The Geotab DIG Adapter's PostgreSQL Level 2 maintenance view, <c>gda."vwStatsForLevel2DigMaintenance"</c>, can be read
    /// when gda holds an index that pgstattuple can't measure. pgstattuple reads B-tree, hash and GiST indexes and raises an
    /// error ("index ... is not supported") for every other access method: BRIN, GIN, SP-GiST and any extension's. The
    /// adapter creates none, but a customer may add one to an adapter table, and the view measured every index that isn't a
    /// B-tree (through gda."fnDigIndexSpaceStats"), so one such index failed every read of the view, and so every Level 2
    /// run. The view now lists only valid B-tree indexes, the only kind the adapter creates: pgstattuple can also fail on a
    /// hash or GiST index on PostgreSQL minor releases before November 2025 (an empty page, which a hash index gains as it
    /// grows).
    /// <para>
    /// The test adds a BRIN, a GIN, an SP-GiST, a GiST, a hash and a B-tree index to gda."DigMaintenanceLogs", reads the
    /// view, and requires the read to succeed, the B-tree to be listed and the other five to be left out. Everything happens
    /// in one transaction, which is rolled back.
    /// </para>
    /// <para>
    /// Opt-in: set GEOTABDIGADAPTER_TEST_POSTGRESQL_CONNECTIONSTRING to a scratch database holding the current gda schema,
    /// with the pgstattuple extension usable by the login; without one, the test is skipped. It reads every gda index, so it
    /// runs in the partition tests' collection, which changes them.
    /// </para>
    /// </summary>
    [Collection(nameof(DIGPartitionDatabaseTestCollection))]
    public class DIGLevel2MaintenanceViewIndexTypesDatabaseTests
    {
        const string Table = "DigMaintenanceLogs";

        // One index of each access method, on the table's timestamp column; the name ends in the access method's name.
        static readonly (string Name, string Definition)[] TestIndexes =
        {
            ("ix_l2indextypes_brin", $@"CREATE INDEX ix_l2indextypes_brin ON gda.""{Table}"" USING brin (""StartTimeUtc"");"),
            ("ix_l2indextypes_gin", $@"CREATE INDEX ix_l2indextypes_gin ON gda.""{Table}"" USING gin ((ARRAY[""StartTimeUtc""]));"),
            ("ix_l2indextypes_spgist", $@"CREATE INDEX ix_l2indextypes_spgist ON gda.""{Table}"" USING spgist (tsrange(""StartTimeUtc"", ""StartTimeUtc"", '[]'));"),
            ("ix_l2indextypes_gist", $@"CREATE INDEX ix_l2indextypes_gist ON gda.""{Table}"" USING gist (tsrange(""StartTimeUtc"", ""StartTimeUtc"", '[]'));"),
            ("ix_l2indextypes_hash", $@"CREATE INDEX ix_l2indextypes_hash ON gda.""{Table}"" USING hash (""StartTimeUtc"");"),
            ("ix_l2indextypes_btree", $@"CREATE INDEX ix_l2indextypes_btree ON gda.""{Table}"" USING btree (""StartTimeUtc"");"),
        };
        static readonly string[] LeftOut = { "ix_l2indextypes_brin", "ix_l2indextypes_gin", "ix_l2indextypes_spgist", "ix_l2indextypes_gist", "ix_l2indextypes_hash" };
        const string Listed = "ix_l2indextypes_btree";

        sealed class ViewRow
        {
            public string IndexName { get; set; }
            public bool? IndexBloatRatioMeasured { get; set; }
        }

        [Fact]
        public async Task TheLevel2MaintenanceView_ReadsWithIndexesPgstattupleCannotMeasure_AndLeavesThemOut()
        {
            var connectionString = ConnectionStringOrSkip("PostgreSQL");
            var cancellationToken = TestContext.Current.CancellationToken;
            await using var connection = await OpenPostgreSqlAsync(connectionString);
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
WHERE ic.relnamespace = 'gda'::regnamespace AND ic.relname LIKE 'ix\_l2indextypes\_%';",
                transaction: transaction, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken))).ToArray();
            Assert.Equal(TestIndexes.Length, accessMethods.Length);
            Assert.All(accessMethods, index => Assert.EndsWith("_" + index.AccessMethod, index.IndexName));

            // The transaction is rolled back when it is disposed, after a failed read too.
            ViewRow[] rows;
            try
            {
                rows = (await connection.QueryAsync<ViewRow>(new CommandDefinition(
                    @"SELECT ""IndexName"", ""IndexBloatRatioMeasured"" FROM gda.""vwStatsForLevel2DigMaintenance"";",
                    transaction: transaction, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken))).ToArray();
            }
            catch (PostgresException exception)
            {
                Assert.Fail($"Reading vwStatsForLevel2DigMaintenance with BRIN, GIN, SP-GiST, GiST and hash indexes in gda failed ({exception.SqlState}: {exception.MessageText}), so every Level 2 run on this database would fail.");
                return;
            }
            await transaction.RollbackAsync(cancellationToken);

            // The B-tree is listed, so that a view listing nothing would not pass.
            var listed = rows.Select(row => row.IndexName).ToHashSet();
            Assert.True(listed.Contains(Listed), $"vwStatsForLevel2DigMaintenance does not list {Listed}, a valid B-tree index.");
            var leftOutListed = LeftOut.Where(listed.Contains).ToArray();
            Assert.True(leftOutListed.Length == 0,
                $"vwStatsForLevel2DigMaintenance lists {string.Join(", ", leftOutListed)}; it must list only valid B-tree indexes.");
        }
    }
}
