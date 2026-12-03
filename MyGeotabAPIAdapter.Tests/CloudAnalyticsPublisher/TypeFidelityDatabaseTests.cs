using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Tests.ConvergenceDatabaseTests;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Type fidelity on a scratch adapter database, opt-in per engine: boundary values in every column of the 29
    /// published tables (<see cref="BoundaryTables"/>), published by the first start's export and snapshots through the
    /// publisher's own reads, read back by DuckDB equal to the database, column for column (<see cref="ConvergenceCheck"/>);
    /// each file's schema and footer as its declaration and the publisher make them, so both engines' files of a table are
    /// alike; and the publication log's file events true to their files (<see cref="PublishedFilesCheck"/>). Beside them,
    /// the engine's catalog of each table holds no column its declaration leaves out.
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public sealed class TypeFidelityDatabaseTests : IDisposable
    {
        readonly string root = Path.Combine(Path.GetTempPath(), "gcap-fidelity-db-tests", Guid.NewGuid().ToString("N")[..8]);

        public void Dispose()
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
        }

        /// <summary>
        /// The engine's catalog of each published table: no column its declaration leaves out, so a column a later adapter
        /// release adds fails here rather than going unpublished, and the boundary generator has values for each.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task EachPublishedTablesCatalog_HoldsOnlyDeclaredColumns(string provider)
        {
            await using var connection = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            foreach (var table in TableDeclarations.All)
            {
                var catalog = (await BoundaryValues.ReadCatalogAsync(connection, provider, table.TableName)).Select(column => column.Name).ToList();
                var undeclared = catalog.Except(table.Columns.Select(column => column.Name), StringComparer.Ordinal).ToList();
                Assert.True(undeclared.Count == 0, $"{provider} {table.TableName} has columns its declaration doesn't publish: {string.Join(", ", undeclared)}.");
                var missing = table.Columns.Select(column => column.Name).Except(catalog, StringComparer.Ordinal).ToList();
                Assert.True(missing.Count == 0, $"{provider} {table.TableName} lacks declared columns: {string.Join(", ", missing)}.");
            }
        }

        /// <summary>
        /// Every column's boundary values, in every published table, inserted before the publisher's first start, which
        /// exports and snapshots them all: each table read back from the files equals the database, column for column,
        /// floats bit for bit; every file's schema and footer are as declared; and the log's file events match the files.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task EveryColumnsBoundaryValues_ExportedByTheFirstStart_ReadBackAsStored(string provider)
        {
            await using var world = await ConvergenceWorld.CreateAsync(provider, Path.Combine(root, "world"),
                publisherSettings: new Dictionary<string, string> { ["PublisherSettings:InitialExport:From"] = "All" });
            var tables = await BoundaryTables.CreateAsync(world.Admin, provider);
            try
            {
                await tables.InsertAllAsync();
                await FinishRunsAsync(world);
                await world.AssertNothingPendingAsync();

                foreach (var table in TableDeclarations.All)
                {
                    await world.AssertConvergedAsync(table, ConvergenceScope.WholeTable, tables.Rows[table.TableName].Count);
                }
                var files = PublishedFilesCheck.AssertFilesMatchTheirLog(world, Path.Combine(root, "reference"));
                Assert.True(files >= TableDeclarations.All.Count, $"{provider}: only {files} data files, fewer than the tables.");
            }
            finally
            {
                await tables.DeleteAsync();
            }
        }
    }
}
