using Dapper;
using Microsoft.Data.SqlClient;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using Npgsql;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The release smoke test's check of a Local destination that a published publisher wrote, against the adapter
    /// database it published from: the lake is sound (<see cref="KillLoopLakeCheck"/>), and every table the database's
    /// <c>gcap.PublishedTable</c> lists as enabled converges with the database, whole (<see cref="ConvergenceCheck"/>).
    /// It prints one line per table with the rows compared, and one line per gap event in the publication log, for the
    /// smoke test's verdict, and fails if no table had a row to compare. Run it only once the adapter has stopped writing and the publisher has published everything
    /// and stopped: the database and the lake must hold still. It runs only when MYGEOTABAPIADAPTER_TEST_SMOKE_LAKE_ROOT
    /// names the destination's root folder, with MYGEOTABAPIADAPTER_TEST_SMOKE_LAKE_ENGINE (PostgreSQL or SQLServer),
    /// MYGEOTABAPIADAPTER_TEST_SMOKE_LAKE_CONNECTIONSTRING (a connection that can read the adapter's tables and gcap's)
    /// and MYGEOTABAPIADAPTER_TEST_SMOKE_LAKE_SOURCE (the MyGeotab database's name, the rows' source); otherwise it is
    /// skipped. It only reads.
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public sealed class SmokeLakeCheckTests : IDisposable
    {
        const string RootVariable = "MYGEOTABAPIADAPTER_TEST_SMOKE_LAKE_ROOT";
        const string EngineVariable = "MYGEOTABAPIADAPTER_TEST_SMOKE_LAKE_ENGINE";
        const string ConnectionStringVariable = "MYGEOTABAPIADAPTER_TEST_SMOKE_LAKE_CONNECTIONSTRING";
        const string SourceVariable = "MYGEOTABAPIADAPTER_TEST_SMOKE_LAKE_SOURCE";

        readonly string scratch = Path.Combine(Path.GetTempPath(), "gcap-smoke-lake-check", Guid.NewGuid().ToString("N")[..8]);

        public void Dispose()
        {
            try
            {
                Directory.Delete(scratch, recursive: true);
            }
            catch (IOException)
            {
            }
        }

        [Fact]
        public async Task TheSmokeTestsLake_IsSound_AndEveryPublishedTableConverges()
        {
            var root = Environment.GetEnvironmentVariable(RootVariable);
            Assert.SkipWhen(string.IsNullOrWhiteSpace(root),
                $"Set {RootVariable}, with {EngineVariable}, {ConnectionStringVariable} and {SourceVariable}, to check a smoke test's lake.");
            var provider = Required(EngineVariable);
            Assert.True(provider == "PostgreSQL" || provider == "SQLServer", $"{EngineVariable} is {provider}: PostgreSQL or SQLServer.");
            var connectionString = Required(ConnectionStringVariable);
            var source = Required(SourceVariable);
            Assert.True(Directory.Exists(root), $"{RootVariable} names {root}, which isn't there.");
            var output = TestContext.Current.TestOutputHelper;
            var token = TestContext.Current.CancellationToken;

            await using DbConnection admin = provider == "PostgreSQL" ? new NpgsqlConnection(connectionString) : new SqlConnection(connectionString);
            await admin.OpenAsync(token);

            var dataFiles = await KillLoopLakeCheck.AssertSoundAsync(admin, provider, root, source, scratch);
            output?.WriteLine($"lake sound: {dataFiles} data files");

            var publishedTable = provider == "SQLServer"
                ? "SELECT [TableName] FROM [gcap].[PublishedTable] WHERE [Enabled] = 1 ORDER BY [TableName];"
                : "SELECT \"TableName\" FROM gcap.\"PublishedTable\" WHERE \"Enabled\" ORDER BY \"TableName\";";
            var names = (await admin.QueryAsync<string>(publishedTable)).ToList();
            Assert.True(names.Count != 0, "gcap.PublishedTable lists no enabled table: the publisher hasn't started against this database.");
            var unknown = names.Where(name => TableDeclarations.All.Any(table => table.TableName == name) == false).ToList();
            Assert.True(unknown.Count == 0, $"gcap.PublishedTable lists tables this test doesn't know: {string.Join(", ", unknown)}.");

            // Every table, before any assertion fails, so one table's difference doesn't hide another's.
            var failures = new List<string>();
            long rowsCompared = 0;
            foreach (var table in TableDeclarations.All.Where(table => names.Contains(table.TableName)))
            {
                try
                {
                    var rows = await ConvergenceCheck.AssertConvergedAsync(admin, provider, root, table, ConvergenceScope.WholeTable);
                    rowsCompared += rows;
                    output?.WriteLine($"table {table.TableName}: converged, {rows.ToString(CultureInfo.InvariantCulture)} rows");
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    output?.WriteLine($"table {table.TableName}: DOES NOT CONVERGE");
                    failures.Add(exception.Message);
                }
            }

            var logFolder = Path.Combine(root, OutputNames.PublicationLogFolder);
            if (Directory.Exists(logFolder) && Directory.EnumerateFiles(logFolder, "*.parquet", SearchOption.AllDirectories).Any())
            {
                var glob = ParquetReadBack.Literal(Path.Combine(logFolder, "**", "*.parquet"));
                foreach (var gap in ParquetReadBack.Query($"SELECT table_name, reason, row_count FROM read_parquet({glob}, hive_partitioning = false) WHERE event = 'gap' ORDER BY log_number, event_number"))
                {
                    output?.WriteLine($"gap {gap[0]}: {gap[1]}, {Convert.ToString(gap[2], CultureInfo.InvariantCulture)} rows");
                }
            }

            Assert.True(failures.Count == 0, string.Join(Environment.NewLine + Environment.NewLine, failures));
            // Two empty sides converge too, so a run that compared nothing would otherwise pass: the smoke test's adapter
            // database always holds rows by now.
            output?.WriteLine($"rows compared: {rowsCompared.ToString(CultureInfo.InvariantCulture)}");
            Assert.True(rowsCompared > 0, "No published table holds a row, in the database or the lake: nothing was compared.");
        }

        static string Required(string variable)
        {
            var value = Environment.GetEnvironmentVariable(variable);
            Assert.False(string.IsNullOrWhiteSpace(value), $"Set {variable} to check a smoke test's lake.");
            return value;
        }
    }
}
