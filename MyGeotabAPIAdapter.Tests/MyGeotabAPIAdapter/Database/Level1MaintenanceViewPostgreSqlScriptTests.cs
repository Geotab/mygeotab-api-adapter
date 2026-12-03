using System;
using System.IO;
using System.Text.RegularExpressions;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Guards the PostgreSQL Level 1 maintenance view, <c>public."vwStatsForLevel1DBMaintenance"</c>, in the two scripts that
    /// define it: the cumulative script, for new installations, and the 5.3.0.0 upgrade, the last definition along the upgrade
    /// path.
    /// <para>
    /// The view leaves out the tables whose names begin with stg_ (the staging tables). Each merge function empties its
    /// staging table with TRUNCATE TABLE, so statistics on one have no lasting value, and an ANALYZE or VACUUM on one, which
    /// Level 1 maintenance runs while the merges do, only delays the merge's TRUNCATE. The filter must be in the view's code,
    /// not only in a comment. It is a regular expression, <c>!~ '^stg_'</c>, in which the underscore is a literal whatever
    /// standard_conforming_strings says (a LIKE pattern would need a backslash escape, which that setting changes).
    /// </para>
    /// <para>
    /// The 5.3.0.0 upgrade's post-checks of the Level 1 and Level 2 views search the stored view text for a constant; each must
    /// occur in the body of the view it is checked against, in both scripts.
    /// </para>
    /// </summary>
    public class Level1MaintenanceViewPostgreSqlScriptTests
    {
        const string ViewName = "public.\"vwStatsForLevel1DBMaintenance\"";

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
        /// The body of the view's CREATE (or CREATE OR REPLACE) VIEW statement in the named script, after AS and before the
        /// semicolon that ends it, with -- comments removed.
        /// </summary>
        static string ReadViewBody(string fileName, string viewName = ViewName)
        {
            var path = Path.Combine(RepositoryRoot(), "MyGeotabAPIAdapter", "Scripts", "PostgreSQL", "v2", fileName);
            Assert.True(File.Exists(path), $"Schema script not found: {path}");
            var script = CodeOnly(File.ReadAllText(path).Replace("\r\n", "\n"));
            var pattern = @"^CREATE\s+(?:OR\s+REPLACE\s+)?VIEW\s+" + Regex.Escape(viewName) + @"\s+AS\s+(.*?);\s*$";
            var matches = Regex.Matches(script, pattern, RegexOptions.Singleline | RegexOptions.Multiline);
            Assert.True(matches.Count == 1, $"Expected exactly one CREATE VIEW for {viewName} in {fileName}, found {matches.Count}.");
            return matches[0].Groups[1].Value.Trim();
        }

        static string CodeOnly(string text) => Regex.Replace(text, @"--[^\n]*", "");

        [Fact]
        public void TheCumulativeScriptAndThe530UpgradeDefineTheSameView()
        {
            var cumulative = Regex.Replace(ReadViewBody("PG_CumulativeSchemaCreation.sql"), @"\s+", " ");
            var upgrade = Regex.Replace(ReadViewBody("PG_5.3.0.0_Upgrade.sql"), @"\s+", " ");
            Assert.Equal(cumulative, upgrade);
        }

        [Theory]
        [InlineData("PG_CumulativeSchemaCreation.sql")]
        [InlineData("PG_5.3.0.0_Upgrade.sql")]
        public void TheViewLeavesOutTheStagingTables(string fileName)
        {
            var body = ReadViewBody(fileName);
            var where = Regex.Match(body, @"\bFROM\s+pg_stat_user_tables\s+WHERE\s+(?<condition>.*?)\s+ORDER\s+BY\b", RegexOptions.Singleline | RegexOptions.IgnoreCase);

            Assert.True(where.Success, $"{ViewName} in {fileName}: no WHERE clause on pg_stat_user_tables found.");
            Assert.True(Regex.IsMatch(where.Groups["condition"].Value, @"\bAND\s+\(pg_stat_user_tables\.schemaname\s*=\s*'public'::name\)\s+AND\s+\(pg_stat_user_tables\.relname\s+!~\s+'\^stg_'::text\)\)$"),
                $"{ViewName} in {fileName} does not leave the staging tables (stg_) out: its WHERE clause must end AND (pg_stat_user_tables.relname !~ '^stg_'::text)).");
        }

        [Fact]
        public void TheUpgradeScriptsViewPostChecksLookForTextOfTheBodies()
        {
            var path = Path.Combine(RepositoryRoot(), "MyGeotabAPIAdapter", "Scripts", "PostgreSQL", "v2", "PG_5.3.0.0_Upgrade.sql");
            var script = CodeOnly(File.ReadAllText(path).Replace("\r\n", "\n"));
            var checks = Regex.Matches(script, @"position\('(?<marker>(?:[^']|'')*)'\s+IN\s+pg_get_viewdef\('(?<view>public\.""\w+"")'::regclass\)\)");

            Assert.True(checks.Count == 2, $"Expected the upgrade's post-checks to search the text of 2 views, found {checks.Count}.");
            foreach (Match check in checks)
            {
                var view = check.Groups["view"].Value;
                var marker = check.Groups["marker"].Value.Replace("''", "'");
                Assert.Equal("'^stg_'", marker);
                foreach (var fileName in new[] { "PG_CumulativeSchemaCreation.sql", "PG_5.3.0.0_Upgrade.sql" })
                {
                    Assert.True(ReadViewBody(fileName, view).Contains(marker, StringComparison.Ordinal),
                        $"A post-check in PG_5.3.0.0_Upgrade.sql looks for \"{marker}\" in {view}, but its body in {fileName} does not contain it, so every run would refuse.");
                }
            }
            Assert.Contains(checks, check => check.Groups["view"].Value == ViewName);
            Assert.Contains(checks, check => check.Groups["view"].Value == "public.\"vwStatsForLevel2DBMaintenance\"");
        }
    }
}
