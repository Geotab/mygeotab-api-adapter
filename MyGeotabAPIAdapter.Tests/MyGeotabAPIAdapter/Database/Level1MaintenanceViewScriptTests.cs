using System;
using System.IO;
using System.Text.RegularExpressions;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Guards how the SQL Server Level 1 maintenance view, <c>vwStatsForLevel1DBMaintenance</c>, reads the statistics'
    /// modification counters, which a result-set check can't see, because a view that holds too much memory still returns
    /// the right rows.
    /// <para>
    /// Each <c>sys.dm_db_stats_properties</c> call on a partitioned table's statistics holds execution memory in proportion to
    /// the table's partition count until its statement ends. A view that makes the calls itself makes every call in one
    /// statement, so on a database with many partitions it can hold gigabytes until it completes. So the view must make no
    /// call itself and must read <c>fnStatsForLevel1DBMaintenance()</c>, whose loop makes one call per statement with scalar
    /// arguments. The function's <c>modification_counter</c> and <c>last_updated</c> must stay nullable: a statistics object
    /// that has never been built returns a row with NULL in both.
    /// </para>
    /// <para>
    /// Both leave out the tables whose names begin with stg_ (the staging tables): each merge empties its staging table with
    /// TRUNCATE TABLE, and updating their statistics while a merge ran could deadlock with it. The function's filter also
    /// keeps it from reading their statistics, which would wait behind a merge's TRUNCATE. Both install paths must store the
    /// same function and view, so the cumulative script's batches and the 5.3.0.0 upgrade's must match, descriptions
    /// included. The upgrade's checks of these objects, and of the Level 2 view, must look for text their bodies hold.
    /// </para>
    /// </summary>
    public class Level1MaintenanceViewScriptTests
    {
        const string ViewName = "[dbo].[vwStatsForLevel1DBMaintenance]";
        const string FunctionName = "[dbo].[fnStatsForLevel1DBMaintenance]";

        static string RepositoryRoot()
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory != null && File.Exists(Path.Combine(directory.FullName, "MyGeotabAPIAdapter.sln")) == false)
            {
                directory = directory.Parent;
            }
            Assert.True(directory != null, $"Could not find MyGeotabAPIAdapter.sln above {AppContext.BaseDirectory}.");
            return directory.FullName;
        }

        /// <summary>
        /// A SQL Server CREATE (or CREATE OR ALTER) batch for the named object, from its CREATE line to the GO that ends it.
        /// </summary>
        static string ReadBatch(string fileName, string objectType, string qualifiedName)
        {
            var path = Path.Combine(RepositoryRoot(), "MyGeotabAPIAdapter", "Scripts", "SQLServer", "v2", fileName);
            Assert.True(File.Exists(path), $"Schema script not found: {path}");
            var script = File.ReadAllText(path).Replace("\r\n", "\n");
            var pattern = @"^CREATE\s+(OR\s+ALTER\s+)?" + objectType + @"\s+" + Regex.Escape(qualifiedName) + @"[\s(].*?(?=^GO\s*$)";
            var matches = Regex.Matches(script, pattern, RegexOptions.Singleline | RegexOptions.Multiline);
            Assert.True(matches.Count == 1, $"Expected exactly one CREATE {objectType} for {qualifiedName} in {fileName}, found {matches.Count}.");
            return matches[0].Value;
        }

        /// <summary>
        /// The whole batch that creates the named object, as SQL Server stores it: from the line after the GO that precedes
        /// its CREATE line, so every comment line before CREATE is included, to the line before the GO that ends it. CREATE OR
        /// ALTER on the CREATE line is read as CREATE, so that the cumulative script's batch and the upgrade's can be compared.
        /// </summary>
        internal static string ReadWholeBatch(string fileName, string objectType, string qualifiedName)
        {
            var path = Path.Combine(RepositoryRoot(), "MyGeotabAPIAdapter", "Scripts", "SQLServer", "v2", fileName);
            Assert.True(File.Exists(path), $"Schema script not found: {path}");
            var lines = File.ReadAllText(path).Replace("\r\n", "\n").Split('\n');
            var createLine = new Regex(@"^CREATE\s+(OR\s+ALTER\s+)?" + objectType + @"\s+" + Regex.Escape(qualifiedName) + @"([\s(]|$)");
            var starts = new System.Collections.Generic.List<int>();
            for (var i = 0; i < lines.Length; i++)
            {
                if (createLine.IsMatch(lines[i]))
                {
                    starts.Add(i);
                }
            }
            Assert.True(starts.Count == 1, $"Expected exactly one CREATE {objectType} for {qualifiedName} in {fileName}, found {starts.Count}.");
            var first = starts[0];
            while (first > 0 && lines[first - 1].Trim() != "GO")
            {
                first--;
            }
            var last = starts[0];
            while (last < lines.Length && lines[last].Trim() != "GO")
            {
                last++;
            }
            Assert.True(first > 0 && last < lines.Length, $"The CREATE {objectType} batch for {qualifiedName} in {fileName} is not between two GO lines.");
            var batch = lines[first..last];
            var offset = starts[0] - first;
            batch[offset] = Regex.Replace(batch[offset], @"^CREATE\s+OR\s+ALTER\s+" + objectType + @"\b", "CREATE " + objectType);
            return string.Join("\n", batch);
        }

        /// <summary>
        /// The batch with its -- comments removed, so that a comment naming the DMV is not taken for a call.
        /// </summary>
        static string CodeOnly(string batch) => Regex.Replace(batch, @"--[^\n]*", "");

        // The filter that leaves the staging tables out: a name starting with the four characters stg_, the underscore
        // bracketed so that LIKE takes it literally.
        const string StagingTableFilter = @"AND\s+tbl\.name\s+NOT\s+LIKE\s+N'stg\[_\]%'";

        public static TheoryData<string> Scripts => new()
        {
            { "MSSQL_CumulativeSchemaCreation.sql" },
            { "MSSQL_5.3.0.0_Upgrade.sql" },
        };

        [Theory]
        [MemberData(nameof(Scripts))]
        public void TheViewMakesNoStatsPropertiesCall(string fileName)
        {
            var code = CodeOnly(ReadBatch(fileName, "VIEW", ViewName));

            Assert.False(Regex.IsMatch(code, @"dm_db_stats_properties\s*\(", RegexOptions.IgnoreCase),
                $"{ViewName} in {fileName} calls sys.dm_db_stats_properties itself; it must read fnStatsForLevel1DBMaintenance() instead.");
        }

        [Theory]
        [MemberData(nameof(Scripts))]
        public void TheViewReadsTheFunction(string fileName)
        {
            var code = CodeOnly(ReadBatch(fileName, "VIEW", ViewName));

            Assert.True(Regex.IsMatch(code, @"\bFROM\s+dbo\.fnStatsForLevel1DBMaintenance\s*\(\s*\)", RegexOptions.IgnoreCase),
                $"{ViewName} in {fileName} does not select from dbo.fnStatsForLevel1DBMaintenance().");
        }

        [Theory]
        [MemberData(nameof(Scripts))]
        public void TheFunctionCallsTheDmvWithScalarArgumentsInsideItsLoop(string fileName)
        {
            var code = CodeOnly(ReadBatch(fileName, "FUNCTION", FunctionName));

            Assert.Single(Regex.Matches(code, @"dm_db_stats_properties\s*\(", RegexOptions.IgnoreCase));
            var loop = Regex.Match(code, @"\bWHILE\b.*?\bBEGIN\b(?<body>.*)\bEND\s*;?\s*RETURN\b", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            Assert.True(loop.Success, $"{FunctionName} in {fileName}: no WHILE loop found.");
            Assert.Matches(new Regex(@"\bsys\.dm_db_stats_properties\s*\(\s*@object_id\s*,\s*@stats_id\s*\)", RegexOptions.IgnoreCase), loop.Groups["body"].Value);
        }

        [Theory]
        [MemberData(nameof(Scripts))]
        public void TheFunctionsValueColumnsAreNullable(string fileName)
        {
            var code = CodeOnly(ReadBatch(fileName, "FUNCTION", FunctionName));
            var returns = Regex.Match(code, @"\bRETURNS\s+@\w+\s+TABLE\s*\((?<columns>.*?)\)\s*AS\b", RegexOptions.Singleline | RegexOptions.IgnoreCase);

            Assert.True(returns.Success, $"{FunctionName} in {fileName}: no RETURNS @table TABLE (...) found.");
            var columns = returns.Groups["columns"].Value;
            Assert.Matches(new Regex(@"\bmodification_counter\s+bigint\s+NULL\b", RegexOptions.IgnoreCase), columns);
            Assert.Matches(new Regex(@"\blast_updated\s+datetime2\s*\(\s*7\s*\)\s+NULL\b", RegexOptions.IgnoreCase), columns);
        }

        [Theory]
        [MemberData(nameof(Scripts))]
        public void TheFunctionLeavesOutTheStagingTables(string fileName)
        {
            var code = CodeOnly(ReadBatch(fileName, "FUNCTION", FunctionName));
            var statsQuery = Regex.Match(code, @"\bINSERT\s+INTO\s+@stats\b(?<query>.*?);", RegexOptions.Singleline | RegexOptions.IgnoreCase);

            Assert.True(statsQuery.Success, $"{FunctionName} in {fileName}: no INSERT INTO @stats found.");
            Assert.True(Regex.IsMatch(statsQuery.Groups["query"].Value, @"\bWHERE\s+sch\.name\s*=\s*'dbo'\s+" + StagingTableFilter, RegexOptions.IgnoreCase),
                $"{FunctionName} in {fileName} does not leave the staging tables (stg_) out of the statistics objects it reads.");
        }

        [Theory]
        [MemberData(nameof(Scripts))]
        public void TheViewLeavesOutTheStagingTables(string fileName)
        {
            var code = CodeOnly(ReadBatch(fileName, "VIEW", ViewName));
            var userTables = Regex.Match(code, @"\bWITH\s+UserTables\s+AS\s*\((?<query>.*?)\)\s*,", RegexOptions.Singleline | RegexOptions.IgnoreCase);

            Assert.True(userTables.Success, $"{ViewName} in {fileName}: no UserTables CTE found.");
            Assert.True(Regex.IsMatch(userTables.Groups["query"].Value, @"\bWHERE\s+sch\.name\s*=\s*'dbo'\s+" + StagingTableFilter + @"\s*$", RegexOptions.IgnoreCase),
                $"{ViewName} in {fileName} does not leave the staging tables (stg_) out of its UserTables CTE.");
        }

        [Fact]
        public void TheCumulativeScriptAndThe530UpgradeDefineTheSameFunctionAndView()
        {
            Assert.Equal(ReadWholeBatch("MSSQL_CumulativeSchemaCreation.sql", "FUNCTION", FunctionName), ReadWholeBatch("MSSQL_5.3.0.0_Upgrade.sql", "FUNCTION", FunctionName));
            Assert.Equal(ReadWholeBatch("MSSQL_CumulativeSchemaCreation.sql", "VIEW", ViewName), ReadWholeBatch("MSSQL_5.3.0.0_Upgrade.sql", "VIEW", ViewName));
        }

        /// <summary>
        /// The 5.3.0.0 upgrade's checks of the Level 1 and Level 2 maintenance objects look for a line of each object's body in
        /// the definition SQL Server stored (CHARINDEX on OBJECT_DEFINITION). A marker that is not in the body would make every
        /// run refuse, and one that is in the old body too would let a wrong one pass, so each must occur in the body of the
        /// object it is checked against, in both scripts, and the staging filter's markers must be the filter itself.
        /// </summary>
        [Fact]
        public void TheUpgradeScriptsMaintenanceChecksLookForLinesOfTheBodies()
        {
            const string Level2ViewName = "[dbo].[vwStatsForLevel2DBMaintenance]";
            var path = Path.Combine(RepositoryRoot(), "MyGeotabAPIAdapter", "Scripts", "SQLServer", "v2", "MSSQL_5.3.0.0_Upgrade.sql");
            var script = File.ReadAllText(path).Replace("\r\n", "\n");
            var checks = Regex.Matches(script, @"CHARINDEX\(N'(?<marker>(?:[^']|'')*)',\s*ISNULL\(OBJECT_DEFINITION\(OBJECT_ID\(N'(?<name>\[dbo\]\.\[\w+\])'");
            var checkedHere = 0;
            var stagingMarkers = 0;

            foreach (Match check in checks)
            {
                var name = check.Groups["name"].Value;
                var objectType = name == ViewName || name == Level2ViewName ? "VIEW" : name == FunctionName ? "FUNCTION" : null;
                if (objectType == null)
                {
                    continue;
                }
                checkedHere++;
                var marker = check.Groups["marker"].Value.Replace("''", "'");
                if (marker.Contains("stg[_]%", StringComparison.Ordinal))
                {
                    stagingMarkers++;
                    Assert.Matches(new Regex("^" + StagingTableFilter.Replace("tbl", "(tbl|obj)") + "$"), marker);
                }
                foreach (var fileName in new[] { "MSSQL_CumulativeSchemaCreation.sql", "MSSQL_5.3.0.0_Upgrade.sql" })
                {
                    // Not the CREATE line: SQL Server stores CREATE OR ALTER as CREATE followed by spaces, so a marker taken
                    // from it would never be found.
                    var batch = ReadBatch(fileName, objectType, name);
                    var body = CodeOnly(batch.Substring(batch.IndexOf('\n') + 1));
                    Assert.True(body.Contains(marker, StringComparison.Ordinal),
                        $"A check in MSSQL_5.3.0.0_Upgrade.sql looks for \"{marker}\" in {name}, but its body in {fileName} does not contain it, so every run would refuse.");
                }
            }

            Assert.True(checkedHere == 7, $"Expected the upgrade's Level 1 and Level 2 checks to look for 7 markers, found {checkedHere}.");
            Assert.True(stagingMarkers == 4, $"Expected the upgrade's checks to look for the staging filter 4 times (the function in both Level 1 checks, the Level 1 view and the Level 2 view), found {stagingMarkers}.");
        }
    }
}
