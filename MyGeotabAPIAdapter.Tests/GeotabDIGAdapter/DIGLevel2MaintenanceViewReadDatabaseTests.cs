using Dapper;
using Dapper.Contrib.Extensions;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.Models;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Tests.DIGPartitionTestDatabase;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Reads the Geotab DIG Adapter's PostgreSQL Level 2 maintenance view, <c>gda."vwStatsForLevel2DigMaintenance"</c>, the
    /// way DatabaseMaintenanceService does - <see cref="BaseRepository{T}"/> over <see cref="DbGdavwStatForLevel2DigMaintenance_PG"/>,
    /// <c>SELECT * ... ORDER BY "RowId"</c> - and checks that both values of <c>IndexBloatRatioMeasured</c> reach the model.
    /// The property starts true, so a column the mapping misses (a renamed property, or a changed alias in the view) would
    /// leave every row true, and the policy would rebuild indexes on the catalog estimate; only a row that arrives false
    /// shows the column is read. The default also hides a NULL in the column - Dapper leaves the property alone - so the
    /// test reads the column a second time as a nullable value, and requires every row to carry true or false.
    /// <para>
    /// Opt-in: set GEOTABDIGADAPTER_TEST_POSTGRESQL_CONNECTIONSTRING to a scratch database holding the current gda schema,
    /// freshly built, with the pgstattuple extension usable by the login; without one, the test is skipped. It only reads,
    /// but it reads every gda index, so it runs in the partition tests' collection, which changes them.
    /// </para>
    /// </summary>
    [Collection(nameof(DIGPartitionDatabaseTestCollection))]
    public class DIGLevel2MaintenanceViewReadDatabaseTests
    {
        // The partial indexes in gda, such as the queues' IX_Q_*_PendingWork: the view always measures them.
        const string PartialIndexesSql = @"
SELECT ic.relname
FROM pg_catalog.pg_index x
JOIN pg_catalog.pg_class ic ON ic.oid = x.indexrelid
JOIN pg_catalog.pg_namespace n ON n.oid = ic.relnamespace
WHERE n.nspname = 'gda' AND x.indpred IS NOT NULL;";

        // The column as the view returns it, without the model's default.
        const string MeasuredColumnSql = @"SELECT ""IndexName"", ""IndexSize"", ""IndexBloatRatioMeasured"" FROM gda.""vwStatsForLevel2DigMaintenance"" ORDER BY ""RowId"";";

        sealed class MeasuredColumnRow
        {
            public string IndexName { get; set; }
            public long IndexSize { get; set; }
            public bool? IndexBloatRatioMeasured { get; set; }
        }

        [Fact]
        public async Task TheAdaptersReadOfTheView_CarriesBothValuesOfIndexBloatRatioMeasured()
        {
            var connectionString = ConnectionStringOrSkip("PostgreSQL");
            List<string> partialIndexes;
            List<MeasuredColumnRow> columnRows;
            await using (var connection = await OpenPostgreSqlAsync(connectionString))
            {
                partialIndexes = (await connection.QueryAsync<string>(PartialIndexesSql)).ToList();
                columnRows = (await connection.QueryAsync<MeasuredColumnRow>(MeasuredColumnSql)).ToList();
            }
            Assert.NotEmpty(partialIndexes);

            // The column itself: never NULL, true for every partial index, false for some one-page index.
            Assert.NotEmpty(columnRows);
            var nullRows = columnRows.Where(row => row.IndexBloatRatioMeasured == null).Select(row => row.IndexName).ToList();
            Assert.True(nullRows.Count == 0, $"IndexBloatRatioMeasured is NULL for {nullRows.Count} index(es), among them {string.Join(", ", nullRows.Take(5))}; the view must say true or false for every row.");
            foreach (var index in partialIndexes)
            {
                var row = Assert.Single(columnRows, row => row.IndexName == index);
                Assert.True(row.IndexBloatRatioMeasured == true, $"The view returns IndexBloatRatioMeasured {row.IndexBloatRatioMeasured?.ToString() ?? "NULL"} for the partial index {index}; it always measures a partial index.");
            }
            Assert.Contains(columnRows, row => row.IndexBloatRatioMeasured == false && row.IndexSize == 8192);

            // As DatabaseMaintenanceService.ReadMaintenanceViewAsync reads it.
            var context = UnitOfWorkPartialCommitDatabaseTests.CreateContext("PostgreSQL", connectionString);
            var sql = $@"SELECT * FROM {SqlMapperExtensions.FormatTableNameForSql(new DIGAdapterDatabaseObjectNames().VwStatsForLevel2DigMaintenanceName, "npgsqlconnection")} ORDER BY ""RowId"";";
            var repository = new BaseRepository<DbGdavwStatForLevel2DigMaintenance_PG>(context, DatabaseResilienceHelper.MaxTimeoutSeconds);
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var rows = (await repository.QueryAsync(sql, null, cancellationTokenSource, true, context)).ToList();

            Assert.NotEmpty(rows);
            foreach (var index in partialIndexes)
            {
                var row = Assert.Single(rows, row => row.IndexName == index);
                Assert.True(row.IndexBloatRatioMeasured, $"The partial index {index} arrived with IndexBloatRatioMeasured false; the view always measures a partial index.");
            }
            // A one-page index (its metapage alone, as on an empty table) is given an estimate of 0 and not measured.
            Assert.Contains(rows, row => row.IndexBloatRatioMeasured == false && row.IndexSize == 8192);
        }
    }
}
