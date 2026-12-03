using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Guards how the Geotab DIG Adapter's PostgreSQL Level 2 maintenance view, <c>gda."vwStatsForLevel2DigMaintenance"</c>,
    /// measures index bloat, which a result-set check can't see, because a view that measures every index still returns the
    /// right rows.
    /// <para>
    /// pgstattuple reads a whole index, so the view first estimates each index's bloat ratio from the catalog, erring high,
    /// and measures only the indexes that estimate can't rule out. These tests check the text that does so: a row is measured
    /// exactly where it has no estimate or its estimate exceeds 0.25 (<c>(e.max_bloat_ratio IS NULL OR e.max_bloat_ratio &gt;
    /// 0.25) AS measured</c>); the view's one call to measure, through <c>gda."fnDigIndexSpaceStats"</c>, sits inside the branch
    /// for measured rows; the IndexBloatRatio column carries the measurement for a measured row and the estimate otherwise;
    /// the view never names pgstattuple itself, because a view that names a function can't be created without it and then
    /// depends on it; the view lists only valid B-tree indexes, the only kind the adapter creates (pgstattuple raises an
    /// error for a BRIN, GIN or SP-GiST index, on older minor releases for a hash or GiST index, and for an invalid index, so
    /// one such index listed would fail every read of the view); an index that is not a B-tree, that is partial, or on a server whose page size is not 8192 bytes, is
    /// not estimable, and so has no estimate and is measured; and the estimate counts 8192 bytes a page, and counts the root
    /// page as used only where the index has three pages or more and its entries cannot fit one leaf page (8152 bytes).
    /// </para>
    /// <para>
    /// Also: each key column's width is charged by the type the index stores it as, read from the index's own attribute; a
    /// key column whose n_distinct was set by hand leaves the index with no estimate; and an index whose distinct count
    /// ANALYZE can't vouch for (on a table of more rows than the statistics sample's size squared, divided by 20) carries its
    /// estimate, flagged, and is measured on its day of the week, counted from the last successful Level 2 run in
    /// <c>gda."DigMaintenanceLogs"</c> (its weekly turn). These tests read the text only: whether the estimate is in fact
    /// never below the real ratio, and whether the turn falls on the right days, is for the database suite
    /// (ReleaseVerification/PG_DigLevel2Tests.sql).
    /// </para>
    /// <para>
    /// The upgrade script's view must also be the cumulative script's, with only CREATE OR REPLACE VIEW in place of CREATE
    /// VIEW, so that an upgraded database measures exactly as a freshly installed one does.
    /// </para>
    /// <para>
    /// Each check is a function of the view text, so that the tests below can show it FAILS on a perturbed view.
    /// </para>
    /// </summary>
    public class DigLevel2MaintenanceViewScriptTests
    {
        const string ViewName = "vwStatsForLevel2DigMaintenance";
        const string CumulativeScript = "PG_CumulativeSchemaCreation.sql";
        const string UpgradeScript = "PG_5.3.0.0_Upgrade.sql";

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
            var path = Path.Combine(RepositoryRoot(), "GeotabDIGAdapter", "Scripts", "PostgreSQL", "v2", fileName);
            Assert.True(File.Exists(path), $"Schema script not found: {path}");
            return File.ReadAllText(path).Replace("\r\n", "\n");
        }

        /// <summary>
        /// The script's one CREATE VIEW (or CREATE OR REPLACE VIEW) statement for the view, from its first line to its
        /// terminating semicolon, with line endings normalised to LF and CREATE OR REPLACE VIEW read as CREATE VIEW.
        /// </summary>
        static string ReadView(string fileName) => ExtractView(ReadScript(fileName), fileName);

        /// <summary>
        /// The one CREATE VIEW (or CREATE OR REPLACE VIEW) statement for the view in a script's text, normalised as
        /// <see cref="ReadView"/> describes.
        /// </summary>
        static string ExtractView(string script, string fileName)
        {
            var matches = Regex.Matches(script.Replace("\r\n", "\n"), @"^CREATE (OR REPLACE )?VIEW gda\.""" + ViewName + @""" AS\s.*?;", RegexOptions.Singleline | RegexOptions.Multiline);
            Assert.True(matches.Count == 1, $"Expected exactly one CREATE VIEW for gda.\"{ViewName}\" in {fileName}, found {matches.Count}.");
            return Regex.Replace(matches[0].Value, @"^CREATE OR REPLACE VIEW ", "CREATE VIEW ");
        }

        /// <summary>
        /// The view with its -- comments removed, so that a comment naming pgstattuple is not taken for a call, and its
        /// whitespace collapsed to single spaces.
        /// </summary>
        static string CodeOnly(string view) => Regex.Replace(Regex.Replace(view, @"--[^\n]*", ""), @"\s+", " ");

        /// <summary>
        /// The WHEN clauses of the estimate's outer CASE that come before its ELSE, in order, each as its condition and its
        /// result.
        /// </summary>
        static List<(string Condition, string Result)> EstimateClauses(string code)
        {
            var estimate = Regex.Match(code, @"\bestimates AS \(.*?\bCASE (?<clauses>.*?) ELSE ");
            if (estimate.Success == false)
            {
                return new List<(string, string)>();
            }
            return Regex.Matches(estimate.Groups["clauses"].Value, @"WHEN (?<condition>.*?) THEN (?<result>.*?)(?= WHEN |$)")
                .Select(clause => (clause.Groups["condition"].Value, clause.Groups["result"].Value))
                .ToList();
        }

        /// <summary>
        /// Checks that an index meeting a condition gets no estimate: the first clause of the estimate's CASE that tests
        /// the column tests it the expected way and gives NULL, and so does every clause before it.
        /// </summary>
        static void ExpectNoBound(List<string> problems, List<(string Condition, string Result)> clauses, string column, string expected, string forbidden, string what)
        {
            var index = clauses.FindIndex(clause => clause.Condition.Contains(column, StringComparison.Ordinal));
            if (index < 0)
            {
                problems.Add($"{what}: no clause of the estimate's CASE tests {column}, so such an index gets an estimate and may never be measured.");
                return;
            }
            var condition = clauses[index].Condition;
            if (condition.Contains(expected, StringComparison.Ordinal) == false || (forbidden != null && condition.Contains(forbidden, StringComparison.Ordinal)))
            {
                problems.Add($"{what}: the estimate's clause \"WHEN {condition}\" does not test {expected}.");
            }
            if (Enumerable.Range(0, index + 1).Any(i => clauses[i].Result.StartsWith("NULL", StringComparison.Ordinal) == false))
            {
                problems.Add($"{what}: such an index does not lead to NULL in the estimate's CASE (a clause up to \"WHEN {condition}\" gives an estimate), so it gets an estimate and may never be measured.");
            }
        }

        /// <summary>
        /// Checks that the view's estimable flag is a plain conjunction holding the expected term, so that an index failing
        /// that term is not estimable.
        /// </summary>
        static void ExpectEstimableTerm(List<string> problems, string code, string term, string what)
        {
            var estimable = Regex.Matches(code, @"\((?<expression>(?:[^()]|\([^()]*\))*)\) AS estimable\b");
            if (estimable.Count != 1)
            {
                problems.Add($"{what}: expected exactly one (...) AS estimable column, found {estimable.Count}. If the view was reworded, update this test to read the new form.");
                return;
            }
            var terms = Regex.Split(estimable[0].Groups["expression"].Value.Trim(), @" AND ");
            if (terms.Any(t => Regex.IsMatch(t, @"\bOR\b")) || terms.Contains(term) == false)
            {
                problems.Add($"{what}: the estimable flag \"{estimable[0].Groups["expression"].Value.Trim()}\" is not a conjunction holding {term}, so such an index may be estimated and never measured.");
            }
        }

        /// <summary>
        /// Checks that every match of a pattern's page-size group is 8192, and that the pattern matches exactly once.
        /// </summary>
        static void ExpectPageSize(List<string> problems, string code, string pattern, string where)
        {
            var matches = Regex.Matches(code, pattern);
            if (matches.Count != 1)
            {
                problems.Add($"Page size: expected exactly one match for {where} (/{pattern}/), found {matches.Count}. If the view was reworded, update this test to read the new form.");
                return;
            }
            if (matches[0].Groups[1].Value != "8192")
            {
                problems.Add($"Page size: {where} uses {matches[0].Groups[1].Value} bytes a page, not 8192: pgstattuple counts a deleted page as 8192 bytes free, so a smaller page lets the estimate fall below the real ratio.");
            }
        }

        /// <summary>
        /// Every way the view's text breaks the rules above. Empty when it keeps them.
        /// </summary>
        public static List<string> FindProblems(string view)
        {
            var problems = new List<string>();
            var code = CodeOnly(view);

            if (Regex.IsMatch(code, @"pgstattuple", RegexOptions.IgnoreCase))
            {
                problems.Add("pgstattuple: the view names pgstattuple. It must measure only through gda.\"fnDigIndexSpaceStats\", whose call is dynamic, or the view can't be created without the extension and then depends on it.");
            }

            var calls = Regex.Matches(code, @"gda\.""fnDigIndexSpaceStats""\s*\(").Count;
            if (calls != 1)
            {
                problems.Add($"Calls: expected exactly one gda.\"fnDigIndexSpaceStats\"( call in the view, found {calls}.");
            }
            if (Regex.IsMatch(code, @"\bWHEN r\.measured THEN \((?:(?!\bWHEN\b|\bEND\b).)*?gda\.""fnDigIndexSpaceStats""\s*\(") == false)
            {
                problems.Add("Measured branch: the gda.\"fnDigIndexSpaceStats\"( call is not inside the WHEN r.measured THEN ( branch, so the view may measure indexes the catalog has ruled out.");
            }
            var measuredFlags = Regex.Matches(code, @"\([^()]*\) AS measured\b");
            if (measuredFlags.Count != 1 || measuredFlags[0].Value != "(e.max_bloat_ratio IS NULL OR e.max_bloat_ratio > 0.25) AS measured")
            {
                problems.Add($"Measured flag: expected exactly one (e.max_bloat_ratio IS NULL OR e.max_bloat_ratio > 0.25) AS measured, found {string.Join(" | ", measuredFlags.Select(match => match.Value))}. An index with no estimate must be measured, and so must one whose estimate exceeds the cutoff.");
            }
            var bloatColumn = Regex.Match(code, @"AS ""IndexSize"", (?<expression>.*?) AS ""IndexBloatRatio""");
            if (bloatColumn.Success == false
                || bloatColumn.Groups["expression"].Value.Contains("CASE WHEN m.measured THEN m.measured_bloat_ratio ELSE m.max_bloat_ratio END", StringComparison.Ordinal) == false)
            {
                problems.Add($"Output: the IndexBloatRatio column (\"{(bloatColumn.Success ? bloatColumn.Groups["expression"].Value : "not found")}\") does not carry CASE WHEN m.measured THEN m.measured_bloat_ratio ELSE m.max_bloat_ratio END - the measurement for a measured row, the estimate otherwise.");
            }

            // Only valid B-tree indexes: pgstattuple raises an error for a BRIN, GIN or SP-GiST index (or an extension's), on
            // minor releases before November 2025 can for a hash or GiST index, and does for an invalid index, so one such index
            // listed would fail every read of the view.
            if (Regex.IsMatch(code, @"\bJOIN pg_catalog\.pg_am am ON am\.oid = ic\.relam WHERE i\.schemaname = 'gda' AND am\.amname = 'btree' AND x\.indisvalid \), key_stats AS \(") == false)
            {
                problems.Add("Access methods: expected index_info to end WHERE i.schemaname = 'gda' AND am.amname = 'btree' AND x.indisvalid, so that the view lists only valid B-tree indexes. Any other index can make pgstattuple raise an error, which fails every read of the view.");
            }

            ExpectEstimableTerm(problems, code, "ii.is_btree", "Not a B-tree");
            ExpectEstimableTerm(problems, code, "NOT ii.is_partial", "Partial");
            ExpectEstimableTerm(problems, code, "pg_catalog.current_setting('block_size') = '8192'", "Server page size");
            ExpectNoBound(problems, EstimateClauses(code), "estimable", "NOT fb.estimable", null, "Not estimable");

            ExpectPageSize(problems, code, @"WHEN fb\.index_size_bytes <= ([0-9]+) THEN 0\.0", "the metapage-only case");
            ExpectPageSize(problems, code, @"\(\(lb\.index_size_bytes / ([0-9]+) - CASE", "the page count");
            ExpectPageSize(problems, code, @"THEN 2 ELSE 1 END\) \* ([0-9]+)\)::double precision AS usable_bytes\b", "the usable bytes of the pages");
            if (Regex.IsMatch(code, @"CASE WHEN lb\.index_size_bytes >= 3 \* 8192 AND lb\.min_live_bytes > 8152 THEN 2 ELSE 1 END") == false)
            {
                problems.Add("Root rule: expected CASE WHEN lb.index_size_bytes >= 3 * 8192 AND lb.min_live_bytes > 8152 THEN 2 ELSE 1 END - the metapage, and the root page only where the index has three pages or more and its entries cannot fit one leaf page - and did not find it.");
            }

            // Key widths by the type the index stores each key column as, read from the index's own attribute at the key's
            // position, not the table column's (a name column is stored as a string of its own length, not in 64 bytes).
            if (Regex.IsMatch(code, @"CROSS JOIN LATERAL unnest\(ii\.indkey::smallint\[\]\) WITH ORDINALITY AS k\(attnum, ord\) ") == false
                || Regex.IsMatch(code, @"LEFT JOIN pg_catalog\.pg_attribute ia ON ia\.attrelid = ii\.index_oid AND ia\.attnum = k\.ord LEFT JOIN pg_catalog\.pg_type t ON t\.oid = ia\.atttypid ") == false
                || Regex.IsMatch(code, @"WHEN t\.typlen > 0 OR \(t\.typname IN \('varchar', 'bpchar'\) AND ia\.atttypmod > 4 AND \(ia\.atttypmod - 4\) \* 4 \+ 4 <= 510\) THEN ") == false)
            {
                problems.Add("Key types: expected each key column's type and typmod to come from the index's own attribute at the key's position (unnest(ii.indkey::smallint[]) WITH ORDINALITY AS k(attnum, ord), pg_attribute ia ON ia.attrelid = ii.index_oid AND ia.attnum = k.ord, pg_type t ON t.oid = ia.atttypid, and ia.atttypmod in the 510-byte test). The table column's type can be wider than what the index stores, which over-counts the entries and lets the estimate fall below the real ratio.");
            }

            // A key column whose n_distinct was set by hand: the index has no estimate (unless unique on NOT NULL columns,
            // where n_distinct plays no part).
            if (Regex.Matches(code, @"\bbool_or\(COALESCE\(a\.attoptions::text LIKE '%n_distinct=%', false\)\) AS n_distinct_set_by_hand\b").Count != 1
                || Regex.IsMatch(code, @"WHEN ii\.indisunique AND ks\.key_columns_not_null THEN [^;]*? WHEN ks\.n_distinct_set_by_hand THEN NULL::double precision ELSE LEAST\(") == false)
            {
                problems.Add("Hand-set n_distinct: expected bool_or(COALESCE(a.attoptions::text LIKE '%n_distinct=%', false)) AS n_distinct_set_by_hand, and WHEN ks.n_distinct_set_by_hand THEN NULL::double precision just before the n_distinct rule's ELSE, so that an index on a column whose n_distinct was set by hand is measured, not estimated from a value ANALYZE did not find.");
            }

            // An index whose distinct count ANALYZE can't vouch for carries its estimate, flagged, and is measured on its day.
            const string untrusted = "(NOT (ii.indisunique AND ks.key_columns_not_null) AND ii.table_tuples > (300 * ks.statistics_target)::double precision ^ 2 / 20) AS distinct_count_untrusted";
            if (Regex.Matches(code, Regex.Escape(untrusted)).Count != 1
                || Regex.Matches(code, Regex.Escape("(300 * ks.statistics_target)::double precision ^ 2 / 20")).Count != 1)
            {
                problems.Add($"Untrusted: expected exactly one {untrusted}, and the sample-size limit nowhere else (it no longer takes the estimate away), so that every index whose distinct count ANALYZE can't vouch for gets the weekly turn.");
            }
            const string turn = "fb.distinct_count_untrusted AND (lr.last_date IS NULL OR pg_catalog.mod(pg_catalog.mod(pg_catalog.hashoid(fb.index_oid)::bigint + 2147483648, 7) - pg_catalog.date_part('dow', lr.last_date)::bigint + 6, 7) + 1 <= lr.today - lr.last_date)";
            var turnClauses = EstimateClauses(code).Where(clause => clause.Condition.Contains("distinct_count_untrusted", StringComparison.Ordinal)).ToList();
            if (turnClauses.Count != 1 || turnClauses[0].Condition != turn || turnClauses[0].Result.StartsWith("NULL", StringComparison.Ordinal) == false)
            {
                problems.Add($"Weekly turn: expected exactly one clause of the estimate's CASE, WHEN {turn} THEN NULL, found {string.Join(" | ", turnClauses.Select(clause => "WHEN " + clause.Condition + " THEN " + clause.Result))}. An index whose distinct count is untrusted must be measured on every day of the week, counted from its oid's hash, that falls after the last successful Level 2 run, up to and including today, and on every run when there is none.");
            }
            if (Regex.IsMatch(code, @"\blast_level2_run AS \( SELECT max\(l\.""StartTimeUtc""\)::date AS last_date, \(pg_catalog\.now\(\) AT TIME ZONE 'UTC'\)::date AS today FROM gda\.""DigMaintenanceLogs"" l WHERE l\.""MaintenanceTypeId"" = [0-9]+ AND l\.""Success"" \), estimates AS \(") == false
                || Regex.IsMatch(code, @"\bFROM free_bytes fb CROSS JOIN last_level2_run lr \), results AS \(") == false)
            {
                problems.Add("Log: expected last_level2_run AS ( SELECT max(l.\"StartTimeUtc\")::date AS last_date, (pg_catalog.now() AT TIME ZONE 'UTC')::date AS today FROM gda.\"DigMaintenanceLogs\" l WHERE l.\"MaintenanceTypeId\" = <Level 2> AND l.\"Success\" ), cross joined to free_bytes in estimates: the date of the last successful Level 2 run, and today, both in UTC whatever the session's time zone.");
            }

            return problems;
        }

        public static TheoryData<string> Scripts => new()
        {
            { CumulativeScript },
            { UpgradeScript },
        };

        [Theory]
        [MemberData(nameof(Scripts))]
        public void TheViewMeasuresOnlyWhereTheCatalogCannotRuleAnIndexOut(string fileName)
        {
            var problems = FindProblems(ReadView(fileName));

            Assert.True(problems.Count == 0, $"gda.\"{ViewName}\" in {fileName}:\n  " + string.Join("\n  ", problems));
        }

        [Fact]
        public void TheUpgradeScriptsView_IsTheCumulativeScripts()
        {
            Assert.Equal(ReadView(CumulativeScript), ReadView(UpgradeScript));
        }

        [Fact]
        public void TheComparison_IgnoresOnlyOrReplaceAndLineEndings()
        {
            // Shows the comparison above can fail: the upgrade script's text read with CRLF line endings still matches the
            // cumulative script's view, and the same text with the measuring cutoff changed does not.
            var upgrade = ReadScript(UpgradeScript);
            Assert.Contains("CREATE OR REPLACE VIEW gda.\"" + ViewName + "\" AS", upgrade);
            var cumulative = ReadView(CumulativeScript);

            Assert.Equal(cumulative, ExtractView(upgrade.Replace("\n", "\r\n"), UpgradeScript));
            Assert.Contains("e.max_bloat_ratio > 0.25)", upgrade);
            Assert.NotEqual(cumulative, ExtractView(upgrade.Replace("e.max_bloat_ratio > 0.25)", "e.max_bloat_ratio > 0.2)"), UpgradeScript));
        }

        [Fact]
        public void AViewNamingPgstattupleOnlyInAComment_IsAccepted()
        {
            // The positive control for the comment stripping: a comment is not a call.
            var view = ReadView(CumulativeScript);
            var commented = view.Replace("), measurements AS (", "), measurements AS (\n    -- measured with pgstattuple, through gda.\"fnDigIndexSpaceStats\"(oid)");
            Assert.NotEqual(view, commented);

            Assert.Empty(FindProblems(commented));
        }

        /// <summary>
        /// One change to the view's text, and the problem the check must then report.
        /// </summary>
        public static IEnumerable<object[]> ViewPerturbations() => new[]
        {
            // Names pgstattuple directly.
            new object[] { "gda.\"fnDigIndexSpaceStats\"(r.index_oid) st)", "public.pgstattuple(r.index_oid::regclass) st)", "pgstattuple:" },
            // A second, unguarded call.
            new object[] { "    FROM estimates e\n", "    FROM estimates e\n    CROSS JOIN LATERAL gda.\"fnDigIndexSpaceStats\"(e.index_oid) x\n", "Calls:" },
            // The call no longer guarded by the measured flag.
            new object[] { "WHEN r.measured THEN (", "WHEN r.index_oid IS NOT NULL THEN (", "Measured branch:" },
            // An index with no estimate no longer measured.
            new object[] { "(e.max_bloat_ratio IS NULL OR e.max_bloat_ratio > 0.25) AS measured", "(e.max_bloat_ratio > 0.25) AS measured", "Measured flag:" },
            // The measurement and the estimate swapped in the IndexBloatRatio column.
            new object[] {
                "COALESCE(CASE WHEN m.measured THEN m.measured_bloat_ratio ELSE m.max_bloat_ratio END, 0.0::double precision) AS \"IndexBloatRatio\"",
                "COALESCE(CASE WHEN m.measured THEN m.max_bloat_ratio ELSE m.measured_bloat_ratio END, 0.0::double precision) AS \"IndexBloatRatio\"",
                "Output:" },
            // Every access method listed, another added, the filter loosened, or under an OR.
            new object[] { "    WHERE i.schemaname = 'gda'\n      AND am.amname = 'btree'\n", "    WHERE i.schemaname = 'gda'\n", "Access methods:" },
            new object[] { "am.amname = 'btree'", "am.amname IN ('btree', 'hash')", "Access methods:" },
            new object[] { "am.amname = 'btree'", "am.amname <> 'brin'", "Access methods:" },
            new object[] { "      AND am.amname = 'btree'\n", "      OR am.amname = 'btree'\n", "Access methods:" },
            // Invalid indexes listed.
            new object[] { "      AND x.indisvalid\n", "", "Access methods:" },
            new object[] { "      AND x.indisvalid\n", "      OR x.indisvalid\n", "Access methods:" },
            // Partial indexes made estimable.
            new object[] { "ii.is_btree AND NOT ii.is_partial AND pg_catalog", "ii.is_btree AND pg_catalog", "Partial:" },
            // Hash and other non-B-tree indexes made estimable.
            new object[] { "ii.is_btree AND NOT ii.is_partial AND pg_catalog", "NOT ii.is_partial AND pg_catalog", "Not a B-tree:" },
            new object[] { "ii.is_btree AND NOT ii.is_partial AND pg_catalog", "ii.is_btree OR NOT ii.is_partial AND pg_catalog", "Not a B-tree:" },
            // Every index made estimable whatever the server's page size.
            new object[] { " AND pg_catalog.current_setting('block_size') = '8192') AS estimable", ") AS estimable", "Server page size:" },
            new object[] { "current_setting('block_size') = '8192') AS estimable", "current_setting('block_size') = '4096') AS estimable", "Server page size:" },
            // The estimable flag no longer leading to NULL.
            new object[] { "WHEN NOT fb.estimable THEN NULL::double precision", "WHEN fb.estimable IS NULL THEN NULL::double precision", "Not estimable:" },
            // An estimate clause placed before the NULL one, so a small partial or hash index gets an estimate of 0.
            new object[] {
                "WHEN NOT fb.estimable THEN NULL::double precision\n            WHEN fb.index_size_bytes <= 8192 THEN 0.0::double precision",
                "WHEN fb.index_size_bytes <= 8192 THEN 0.0::double precision\n            WHEN NOT fb.estimable THEN NULL::double precision",
                "does not lead to NULL" },
            // The API Adapter's former 8152 bytes a page.
            new object[] { "            * 8192)::double precision AS usable_bytes", "            * 8152)::double precision AS usable_bytes", "Page size:" },
            new object[] { "((lb.index_size_bytes / 8192\n", "((lb.index_size_bytes / 8152\n", "Page size:" },
            new object[] { "WHEN fb.index_size_bytes <= 8192 THEN 0.0", "WHEN fb.index_size_bytes <= 8152 THEN 0.0", "Page size:" },
            // The root page counted from two pages.
            new object[] { ">= 3 * 8192 AND lb.min_live_bytes > 8152 THEN 2 ELSE 1 END", ">= 2 * 8192 AND lb.min_live_bytes > 8152 THEN 2 ELSE 1 END", "Root rule:" },
            // The root page counted from three pages alone, although a crash during the first split can leave a root that
            // is still a leaf page beside an empty page.
            new object[] { ">= 3 * 8192 AND lb.min_live_bytes > 8152 THEN 2 ELSE 1 END", ">= 3 * 8192 THEN 2 ELSE 1 END", "Root rule:" },
            // The root page not counted at all.
            new object[] { ">= 3 * 8192 AND lb.min_live_bytes > 8152 THEN 2 ELSE 1 END", ">= 3 * 8192 AND lb.min_live_bytes > 8152 THEN 1 ELSE 1 END", "Root rule:" },
            // Key types read from the table column instead of the index's attribute, or from the wrong index attribute.
            new object[] { "ia.attnum = k.ord", "ia.attnum = k.attnum", "Key types:" },
            new object[] { "LEFT JOIN pg_catalog.pg_type t ON t.oid = ia.atttypid", "LEFT JOIN pg_catalog.pg_type t ON t.oid = a.atttypid", "Key types:" },
            new object[] { "ia.atttypmod > 4 AND (ia.atttypmod - 4) * 4 + 4 <= 510", "a.atttypmod > 4 AND (a.atttypmod - 4) * 4 + 4 <= 510", "Key types:" },
            // A hand-set n_distinct trusted, or not recognised.
            new object[] { "            WHEN ks.n_distinct_set_by_hand\n                THEN NULL::double precision\n", "", "Hand-set n_distinct:" },
            new object[] { "LIKE '%n_distinct=%'", "LIKE '%n_distinct_inherited=%'", "Hand-set n_distinct:" },
            // The untrusted flag loosened, or the old rule that took the estimate away kept beside it.
            new object[] { "^ 2 / 20) AS distinct_count_untrusted", "^ 2 / 2) AS distinct_count_untrusted", "Untrusted:" },
            new object[] {
                "            WHEN ks.n_distinct_set_by_hand\n",
                "            WHEN ii.table_tuples > (300 * ks.statistics_target)::double precision ^ 2 / 20\n                THEN NULL::double precision\n            WHEN ks.n_distinct_set_by_hand\n",
                "Untrusted:" },
            // The weekly turn dropped, inverted, shifted by a day, or no longer spread by the oid's hash.
            new object[] { "WHEN fb.distinct_count_untrusted\n", "WHEN fb.distinct_count_untrusted IS NULL\n", "Weekly turn:" },
            new object[] { "AND (lr.last_date IS NULL\n", "AND (lr.last_date IS NOT NULL\n", "Weekly turn:" },
            new object[] { "+ 1 <= lr.today - lr.last_date)", "+ 1 < lr.today - lr.last_date)", "Weekly turn:" },
            new object[] { "pg_catalog.mod(pg_catalog.hashoid(fb.index_oid)::bigint + 2147483648, 7)", "pg_catalog.mod(fb.index_oid::bigint, 7)", "Weekly turn:" },
            new object[] { "<= lr.today - lr.last_date)\n                THEN NULL::double precision", "<= lr.today - lr.last_date)\n                THEN 0.0::double precision", "Weekly turn:" },
            // The log lookup counting failed runs, the end of a run, or today in the session's time zone.
            new object[] { "WHERE l.\"MaintenanceTypeId\" = 2 AND l.\"Success\"", "WHERE l.\"MaintenanceTypeId\" = 2", "Log:" },
            new object[] { "max(l.\"StartTimeUtc\")::date", "max(l.\"EndTimeUtc\")::date", "Log:" },
            new object[] { "(pg_catalog.now() AT TIME ZONE 'UTC')::date AS today", "pg_catalog.now()::date AS today", "Log:" },
        };

        [Theory]
        [MemberData(nameof(ViewPerturbations))]
        public void AChangedView_IsReported(string original, string replacement, string expectedProblem)
        {
            var view = ReadView(CumulativeScript);
            Assert.True(view.Contains(original, StringComparison.Ordinal), $"The perturbation's anchor '{original}' is not in the view, so it would test nothing.");

            var problems = FindProblems(view.Replace(original, replacement));

            Assert.Contains(problems, problem => problem.Contains(expectedProblem, StringComparison.Ordinal));
        }
    }
}
