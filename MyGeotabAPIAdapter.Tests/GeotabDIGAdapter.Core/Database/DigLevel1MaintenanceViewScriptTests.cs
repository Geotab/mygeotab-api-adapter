using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Guards how the Geotab DIG Adapter's SQL Server Level 1 maintenance view, <c>vwStatsForLevel1DigMaintenance</c>, reads
    /// the statistics' modification counters, which a result-set check can't see, because a view that holds too much memory
    /// still returns the right rows.
    /// <para>
    /// Each <c>sys.dm_db_stats_properties</c> call on a partitioned table's statistics holds execution memory in proportion to
    /// the table's partition count until its statement ends. A view that makes the calls itself makes every call in one
    /// statement, and its plan can make one for every statistics object in the database before the gda filter, so on a
    /// database with many partitions, or one shared with the MyGeotab API Adapter, it can hold gigabytes until it completes.
    /// So the view must make no call itself and must read <c>fnStatsForLevel1DigMaintenance()</c>, whose loop makes one call
    /// per statement with scalar arguments, for gda statistics objects only. The function's <c>modification_counter</c> and
    /// <c>last_updated</c> must stay nullable: a statistics object that has never been built returns a row with NULL in both.
    /// </para>
    /// <para>
    /// The upgrade script's function and view batches must also be the cumulative script's, comment lines included, with
    /// only CREATE OR ALTER in place of CREATE: SQL Server stores the comment lines before CREATE as part of each definition,
    /// so any other difference makes an upgraded database's definitions differ from a freshly installed one's.
    /// </para>
    /// </summary>
    public class DigLevel1MaintenanceViewScriptTests
    {
        const string ViewName = "[gda].[vwStatsForLevel1DigMaintenance]";
        const string FunctionName = "[gda].[fnStatsForLevel1DigMaintenance]";
        // The provisioning claim procedure, which the same upgrade script alters in place and checks the same way.
        const string ProcedureName = "[gda].[spClaimQProvisionDevicesBatch]";
        // The Level 2 maintenance view, which the same upgrade script alters in place and checks the same way.
        const string Level2ViewName = "[gda].[vwStatsForLevel2DigMaintenance]";
        const string CumulativeScript = "MSSQL_CumulativeSchemaCreation.sql";
        const string UpgradeScript = "MSSQL_5.3.0.0_Upgrade.sql";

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

        static string ReadScript(string fileName)
        {
            var path = Path.Combine(RepositoryRoot(), "GeotabDIGAdapter", "Scripts", "SQLServer", "v2", fileName);
            Assert.True(File.Exists(path), $"Schema script not found: {path}");
            return File.ReadAllText(path).Replace("\r\n", "\n");
        }

        /// <summary>
        /// A SQL Server CREATE (or CREATE OR ALTER) batch for the named object, from its CREATE line to the GO that ends it.
        /// </summary>
        static string ReadBatch(string fileName, string objectType, string qualifiedName)
        {
            var script = ReadScript(fileName);
            var pattern = @"^CREATE\s+(OR\s+ALTER\s+)?" + objectType + @"\s+" + Regex.Escape(qualifiedName) + @"[\s(].*?(?=^GO\s*$)";
            var matches = Regex.Matches(script, pattern, RegexOptions.Singleline | RegexOptions.Multiline);
            Assert.True(matches.Count == 1, $"Expected exactly one CREATE {objectType} for {qualifiedName} in {fileName}, found {matches.Count}.");
            return matches[0].Value;
        }

        /// <summary>
        /// The whole batch that creates the named object, as SQL Server stores it: from the line after the GO that precedes
        /// its CREATE line, so the comment lines before CREATE are included, to the line before the GO that ends it. CREATE OR
        /// ALTER on the CREATE line is read as CREATE.
        /// </summary>
        internal static string ReadWholeBatch(string fileName, string objectType, string qualifiedName)
        {
            var lines = ReadScript(fileName).Split('\n');
            var createLine = new Regex(@"^CREATE\s+(OR\s+ALTER\s+)?" + objectType + @"\s+" + Regex.Escape(qualifiedName) + @"([\s(]|$)");
            var starts = Enumerable.Range(0, lines.Length).Where(i => createLine.IsMatch(lines[i])).ToList();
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
            var batch = lines.Skip(first).Take(last - first).ToArray();
            var offset = starts[0] - first;
            batch[offset] = Regex.Replace(batch[offset], @"^CREATE\s+OR\s+ALTER\s+" + objectType + @"\b", "CREATE " + objectType);
            return string.Join("\n", batch);
        }

        /// <summary>
        /// The batch with its -- comments removed, so that a comment naming the DMV is not taken for a call.
        /// </summary>
        static string CodeOnly(string batch) => Regex.Replace(batch, @"--[^\n]*", "");

        public static TheoryData<string> Scripts => new()
        {
            { CumulativeScript },
            { UpgradeScript },
        };

        [Theory]
        [MemberData(nameof(Scripts))]
        public void TheViewMakesNoStatsPropertiesCall(string fileName)
        {
            var code = CodeOnly(ReadBatch(fileName, "VIEW", ViewName));

            Assert.False(Regex.IsMatch(code, @"dm_db_stats_properties\s*\(", RegexOptions.IgnoreCase),
                $"{ViewName} in {fileName} calls sys.dm_db_stats_properties itself; it must read fnStatsForLevel1DigMaintenance() instead.");
        }

        [Theory]
        [MemberData(nameof(Scripts))]
        public void TheViewReadsTheFunction(string fileName)
        {
            var code = CodeOnly(ReadBatch(fileName, "VIEW", ViewName));

            Assert.True(Regex.IsMatch(code, @"\bFROM\s+\[gda\]\.\[fnStatsForLevel1DigMaintenance\]\s*\(\s*\)", RegexOptions.IgnoreCase),
                $"{ViewName} in {fileName} does not select from [gda].[fnStatsForLevel1DigMaintenance]().");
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
        public void TheFunctionReadsOnlyGdaStatistics(string fileName)
        {
            var code = CodeOnly(ReadBatch(fileName, "FUNCTION", FunctionName));
            var collect = Regex.Match(code, @"\bINSERT\s+INTO\s+@stats\b(?<statement>.*?);", RegexOptions.Singleline | RegexOptions.IgnoreCase);

            Assert.True(collect.Success, $"{FunctionName} in {fileName}: no INSERT INTO @stats found.");
            Assert.Matches(new Regex(@"\bFROM\s+sys\.stats\b", RegexOptions.IgnoreCase), collect.Groups["statement"].Value);
            Assert.Matches(new Regex(@"\bWHERE\s+sch\.\[?name\]?\s*=\s*'gda'", RegexOptions.IgnoreCase), collect.Groups["statement"].Value);
        }

        [Theory]
        [MemberData(nameof(Scripts))]
        public void TheFunctionsValueColumnsAreNullable(string fileName)
        {
            var code = CodeOnly(ReadBatch(fileName, "FUNCTION", FunctionName));
            var returns = Regex.Match(code, @"\bRETURNS\s+@\w+\s+TABLE\s*\((?<columns>.*?)\)\s*AS\b", RegexOptions.Singleline | RegexOptions.IgnoreCase);

            Assert.True(returns.Success, $"{FunctionName} in {fileName}: no RETURNS @table TABLE (...) found.");
            var columns = returns.Groups["columns"].Value;
            Assert.Matches(new Regex(@"\[?\bmodification_counter\]?\s+bigint\s+NULL\b", RegexOptions.IgnoreCase), columns);
            Assert.Matches(new Regex(@"\[?\blast_updated\]?\s+datetime2\s*\(\s*7\s*\)\s+NULL\b", RegexOptions.IgnoreCase), columns);
        }

        [Theory]
        [InlineData("FUNCTION", FunctionName)]
        [InlineData("VIEW", ViewName)]
        [InlineData("PROCEDURE", ProcedureName)]
        public void TheUpgradeScriptsBatch_IsTheCumulativeScripts(string objectType, string qualifiedName)
        {
            var cumulative = ReadWholeBatch(CumulativeScript, objectType, qualifiedName);
            var upgrade = ReadWholeBatch(UpgradeScript, objectType, qualifiedName);

            Assert.Equal(cumulative, upgrade);
        }

        /// <summary>
        /// The upgrade script's checks look for a line of each object's body in the definition SQL Server stored (CHARINDEX on
        /// OBJECT_DEFINITION). A line that is no longer in the body would make every run refuse, so each must occur in the body
        /// of the object whose definition it is checked against.
        /// </summary>
        [Fact]
        public void TheUpgradeScriptsChecksLookForLinesOfTheBodies()
        {
            var script = ReadScript(UpgradeScript);
            var checks = Regex.Matches(script, @"CHARINDEX\(N'(?<marker>(?:[^']|'')*)',\s*ISNULL\(OBJECT_DEFINITION\(OBJECT_ID\(N'(?<name>\[gda\]\.\[\w+\])'");

            Assert.True(checks.Count >= 3, $"Expected the {UpgradeScript} checks to test at least three definitions, found {checks.Count}.");
            foreach (Match check in checks)
            {
                var name = check.Groups["name"].Value;
                var objectType = name == ViewName || name == Level2ViewName ? "VIEW" : name == FunctionName ? "FUNCTION" : name == ProcedureName ? "PROCEDURE" : null;
                Assert.True(objectType != null, $"A check in {UpgradeScript} tests the definition of {name}, which is none of {ViewName}, {Level2ViewName}, {FunctionName} and {ProcedureName}.");
                var marker = check.Groups["marker"].Value.Replace("''", "'");
                // Not the CREATE line: SQL Server stores CREATE OR ALTER as CREATE followed by spaces, so a marker taken
                // from it would never be found.
                var batch = ReadBatch(UpgradeScript, objectType, name);
                var body = CodeOnly(batch.Substring(batch.IndexOf('\n') + 1));
                Assert.True(body.Contains(marker, StringComparison.Ordinal),
                    $"A check in {UpgradeScript} looks for \"{marker}\" in {name}, but its body does not contain it, so every run would refuse.");
            }
        }
    }
}
