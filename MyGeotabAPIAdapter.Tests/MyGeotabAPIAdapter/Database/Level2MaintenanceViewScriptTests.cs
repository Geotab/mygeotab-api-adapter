using MyGeotabAPIAdapter.Services;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Guards the PostgreSQL Level 2 maintenance view, <c>public."vwStatsForLevel2DBMaintenance"</c>, in the two scripts that
    /// define it: the cumulative script, for new installations, and the 5.3.0.0 upgrade, the last definition along the upgrade
    /// path.
    /// <para>
    /// The view calls pgstattuple, which reads an index in full, only for an index whose catalog estimate - an upper bound on
    /// its bloat ratio - exceeds a cutoff. That cutoff must not be above the service's rebuild threshold: an index whose real
    /// ratio lay between the two would carry its estimate, not be measured, and so never be rebuilt. Nothing at runtime would
    /// show it. And pgstattuple must be called only in that measured branch, or the view reads every index again.
    /// </para>
    /// <para>
    /// The view must list only valid B-tree indexes, the only kind the adapter creates: pgstattuple raises an error for a
    /// BRIN, GIN or SP-GiST index, on older minor releases for a hash or GiST index, and for an invalid index of any kind,
    /// so one such index in public would fail every read of the view, and every Level 2 run.
    /// </para>
    /// <para>
    /// Each check is a function of the view's text, so that the tests below can show it fails on perturbed text.
    /// </para>
    /// </summary>
    public class Level2MaintenanceViewScriptTests
    {
        const string ViewName = "public.\"vwStatsForLevel2DBMaintenance\"";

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
        static string ReadViewBody(string fileName)
        {
            var path = Path.Combine(RepositoryRoot(), "MyGeotabAPIAdapter", "Scripts", "PostgreSQL", "v2", fileName);
            Assert.True(File.Exists(path), $"Schema script not found: {path}");
            var script = CodeOnly(File.ReadAllText(path).Replace("\r\n", "\n"));
            var pattern = @"^CREATE\s+(?:OR\s+REPLACE\s+)?VIEW\s+" + Regex.Escape(ViewName) + @"\s+AS\s+(.*?);\s*$";
            var matches = Regex.Matches(script, pattern, RegexOptions.Singleline | RegexOptions.Multiline);
            Assert.True(matches.Count == 1, $"Expected exactly one CREATE VIEW for {ViewName} in {fileName}, found {matches.Count}.");
            return matches[0].Groups[1].Value.Trim();
        }

        static string CodeOnly(string text) => Regex.Replace(text, @"--[^\n]*", "");

        /// <summary>
        /// Every literal the view compares the upper bound against when it decides whether to measure.
        /// </summary>
        static double[] MeasuringCutoffs(string body) =>
            Regex.Matches(body, @"max_bloat_ratio\s*>\s*\((\d+(?:\.\d+)?)\)::double precision")
                .Select(match => double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture))
                .ToArray();

        /// <summary>
        /// Whether the view's cutoff is used consistently - in both the measuring CASE and the IndexBloatRatioMeasured flag,
        /// with the same value - and lies above 0 and at or below <paramref name="rebuildThreshold"/>.
        /// </summary>
        static bool CutoffAgreesWithThreshold(string body, double rebuildThreshold)
        {
            var cutoffs = MeasuringCutoffs(body);
            return cutoffs.Length >= 2 && cutoffs.Distinct().Count() == 1 && cutoffs[0] > 0 && cutoffs[0] <= rebuildThreshold;
        }

        /// <summary>
        /// Whether the body calls pgstattuple exactly once, as the measured branch of a CASE: THEN ( SELECT ... FROM
        /// public.pgstattuple(.
        /// </summary>
        static bool PgstattupleOnlyInTheMeasuredBranch(string body)
        {
            var calls = Regex.Matches(body, @"pgstattuple\s*\(", RegexOptions.IgnoreCase).Count;
            var guarded = Regex.Matches(body, @"WHEN\s*\(\(e\.max_bloat_ratio IS NULL\) OR \(e\.max_bloat_ratio\s*>\s*\([\d.]+\)::double precision\)\)\s*THEN\s*\(\s*SELECT\b[^;]*?FROM\s+public\.pgstattuple\s*\(", RegexOptions.IgnoreCase).Count;
            return calls == 1 && guarded == 1;
        }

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
        public void TheMeasuringCutoffIsAtOrBelowTheRebuildThreshold(string fileName)
        {
            var body = ReadViewBody(fileName);
            Assert.True(CutoffAgreesWithThreshold(body, DatabaseMaintenanceService2.PG_ReindexThreshold_BloatRatio),
                $"{ViewName} in {fileName}: measuring cutoffs [{string.Join(", ", MeasuringCutoffs(body))}] must be one value, above 0 and at or below the service's rebuild threshold {DatabaseMaintenanceService2.PG_ReindexThreshold_BloatRatio}.");
        }

        [Theory]
        [InlineData("PG_CumulativeSchemaCreation.sql")]
        [InlineData("PG_5.3.0.0_Upgrade.sql")]
        public void TheViewCallsPgstattupleOnlyForIndexesItMeasures(string fileName)
        {
            Assert.True(PgstattupleOnlyInTheMeasuredBranch(ReadViewBody(fileName)),
                $"{ViewName} in {fileName} must call pgstattuple exactly once, in the CASE branch taken only for an index whose upper bound exceeds the cutoff or is unknown.");
        }

        /// <summary>
        /// The terms ANDed together at the top level of the WHERE clause of the view's index_info CTE, whitespace collapsed;
        /// <c>null</c> if there is no such CTE or WHERE clause. A clause with an OR at its top level is returned whole, as one
        /// term, so that no term of it counts as a condition every row meets.
        /// </summary>
        static string[] IndexInfoConjuncts(string body)
        {
            var indexInfo = Regex.Match(body, @"\bWITH\s+index_info\s+AS\s*\((?<query>.*?)\),\s*key_stats\s+AS\b", RegexOptions.Singleline);
            if (indexInfo.Success == false)
            {
                return null;
            }
            var where = Regex.Match(indexInfo.Groups["query"].Value, @"\bWHERE\s+(?<condition>.*?)\s*$", RegexOptions.Singleline);
            if (where.Success == false)
            {
                return null;
            }
            var condition = Regex.Replace(where.Groups["condition"].Value, @"\s+", " ").Trim();
            if (condition.StartsWith('(') && ClosingParenthesis(condition, 0) == condition.Length - 1)
            {
                condition = condition.Substring(1, condition.Length - 2);
            }
            var terms = new List<string>();
            int depth = 0, start = 0;
            for (int i = 0; i < condition.Length; i++)
            {
                depth += condition[i] == '(' ? 1 : condition[i] == ')' ? -1 : 0;
                if (depth != 0)
                {
                    continue;
                }
                if (string.CompareOrdinal(condition, i, " OR ", 0, 4) == 0)
                {
                    return new[] { condition };
                }
                if (string.CompareOrdinal(condition, i, " AND ", 0, 5) == 0)
                {
                    terms.Add(condition.Substring(start, i - start));
                    start = i + 5;
                }
            }
            terms.Add(condition.Substring(start));
            return terms.ToArray();
        }

        /// <summary>
        /// The index of the parenthesis that closes the one at <paramref name="open"/>, or -1.
        /// </summary>
        static int ClosingParenthesis(string text, int open)
        {
            int depth = 0;
            for (int i = open; i < text.Length; i++)
            {
                depth += text[i] == '(' ? 1 : text[i] == ')' ? -1 : 0;
                if (depth == 0)
                {
                    return i;
                }
            }
            return -1;
        }

        /// <summary>
        /// The access-method term: the view lists only B-tree indexes, the only kind the adapter creates. pgstattuple raises
        /// an error for a BRIN, GIN or SP-GiST index (or an extension's), and on PostgreSQL minor releases before November 2025
        /// can for a hash or GiST index too, so one such index listed would fail every read of the view.
        /// </summary>
        const string AccessMethodTerm = "(am.amname = 'btree'::name)";

        static bool ListsOnlyAccessMethodsPgstattupleReads(string body) => IndexInfoConjuncts(body)?.Contains(AccessMethodTerm) == true;

        /// <summary>
        /// The validity term: pgstattuple raises an error for an invalid index (one a failed CREATE INDEX CONCURRENTLY or
        /// REINDEX INDEX CONCURRENTLY leaves behind), whatever its access method, so the view must leave such an index out.
        /// </summary>
        const string ValidityTerm = "x.indisvalid";

        static bool ListsOnlyValidIndexes(string body) => IndexInfoConjuncts(body)?.Contains(ValidityTerm) == true;

        /// <summary>
        /// The view leaves out the indexes of tables whose names begin with stg_ (the staging tables): each merge empties its
        /// staging table, so rebuilding one of its indexes is pointless. relname in pg_stat_user_indexes is the table's name.
        /// </summary>
        [Theory]
        [InlineData("PG_CumulativeSchemaCreation.sql")]
        [InlineData("PG_5.3.0.0_Upgrade.sql")]
        public void TheViewLeavesOutTheStagingTablesIndexes(string fileName)
        {
            var terms = IndexInfoConjuncts(ReadViewBody(fileName));

            Assert.True(terms != null, $"{ViewName} in {fileName}: no index_info CTE with a WHERE clause found.");
            Assert.True(terms.Contains("(i.schemaname = 'public'::name)") && terms.Contains("(i.relname !~ '^stg_'::text)"),
                $"{ViewName} in {fileName} does not leave the staging tables' indexes out: index_info's WHERE clause must AND (i.schemaname = 'public'::name) and (i.relname !~ '^stg_'::text); its terms are: {string.Join(" | ", terms)}.");
        }

        [Theory]
        [InlineData("PG_CumulativeSchemaCreation.sql")]
        [InlineData("PG_5.3.0.0_Upgrade.sql")]
        public void TheViewListsOnlyIndexesPgstattupleCanRead(string fileName)
        {
            var body = ReadViewBody(fileName);

            Assert.True(ListsOnlyAccessMethodsPgstattupleReads(body),
                $"{ViewName} in {fileName}: index_info's WHERE clause must AND {AccessMethodTerm}, so that the view lists only B-tree indexes; its terms are: {string.Join(" | ", IndexInfoConjuncts(body) ?? Array.Empty<string>())}.");
        }

        [Theory]
        [InlineData("PG_CumulativeSchemaCreation.sql")]
        [InlineData("PG_5.3.0.0_Upgrade.sql")]
        public void TheViewListsOnlyValidIndexes(string fileName)
        {
            var body = ReadViewBody(fileName);

            Assert.True(ListsOnlyValidIndexes(body),
                $"{ViewName} in {fileName}: index_info's WHERE clause must AND {ValidityTerm}, so that the view leaves out an invalid index, for which pgstattuple raises an error; its terms are: {string.Join(" | ", IndexInfoConjuncts(body) ?? Array.Empty<string>())}.");
        }

        [Fact]
        public void TheValidityCheck_Fails_WithoutTheTerm_UnderAnOr_AndNegated()
        {
            var body = ReadViewBody("PG_CumulativeSchemaCreation.sql");
            Assert.True(ListsOnlyValidIndexes(body));
            Assert.Contains(" AND " + ValidityTerm + ")", body);

            Assert.False(ListsOnlyValidIndexes(body.Replace(" AND " + ValidityTerm + ")", ")")));
            Assert.False(ListsOnlyValidIndexes(body.Replace(" AND " + ValidityTerm + ")", " OR " + ValidityTerm + ")")));
            Assert.False(ListsOnlyValidIndexes(body.Replace(" AND " + ValidityTerm + ")", " AND (NOT " + ValidityTerm + "))")));
        }

        [Fact]
        public void TheAccessMethodCheck_Fails_WithoutTheTerm_WithAnotherAccessMethod_UnderAnOr_AndNegated()
        {
            var body = ReadViewBody("PG_CumulativeSchemaCreation.sql");
            Assert.True(ListsOnlyAccessMethodsPgstattupleReads(body));
            Assert.Contains(" AND " + AccessMethodTerm, body);

            Assert.False(ListsOnlyAccessMethodsPgstattupleReads(body.Replace(" AND " + AccessMethodTerm, "")));
            Assert.False(ListsOnlyAccessMethodsPgstattupleReads(body.Replace(AccessMethodTerm, "(am.amname = ANY (ARRAY['btree'::name, 'hash'::name]))")));
            Assert.False(ListsOnlyAccessMethodsPgstattupleReads(body.Replace(AccessMethodTerm, "(am.amname <> 'brin'::name)")));
            Assert.False(ListsOnlyAccessMethodsPgstattupleReads(body.Replace(" AND " + AccessMethodTerm, " OR " + AccessMethodTerm)));
            Assert.False(ListsOnlyAccessMethodsPgstattupleReads(body.Replace(" AND " + AccessMethodTerm, " AND (NOT " + AccessMethodTerm + ")")));
            // The staging check reads the same clause: it still passes with the term, and fails under an OR.
            var terms = IndexInfoConjuncts(body.Replace("(i.relname !~ '^stg_'::text) AND", "(i.relname !~ '^stg_'::text) OR"));
            Assert.DoesNotContain("(i.relname !~ '^stg_'::text)", terms);
        }

        [Fact]
        public void TheCutoffCheck_Fails_OnACutoffAboveTheThreshold_OnTwoDifferentCutoffs_AndOnAMissingFlag()
        {
            var body = ReadViewBody("PG_CumulativeSchemaCreation.sql");
            var cutoff = MeasuringCutoffs(body)[0].ToString(CultureInfo.InvariantCulture);
            var literal = $"({cutoff})::double precision";

            Assert.False(CutoffAgreesWithThreshold(body.Replace(literal, "(0.35)::double precision"), 0.3));
            var firstAt = body.IndexOf(literal, StringComparison.Ordinal);
            Assert.False(CutoffAgreesWithThreshold(body.Substring(0, firstAt) + "(0.2)::double precision" + body.Substring(firstAt + literal.Length), 0.3));
            Assert.False(CutoffAgreesWithThreshold(body, MeasuringCutoffs(body)[0] - 0.01));
            var lastAt = body.LastIndexOf(literal, StringComparison.Ordinal);
            Assert.False(CutoffAgreesWithThreshold(body.Substring(0, lastAt) + "(x)" + body.Substring(lastAt + literal.Length), 0.3));
        }

        [Fact]
        public void ThePgstattupleCheck_Fails_OnAnUnguardedCall_AndOnASecondCall()
        {
            var body = ReadViewBody("PG_CumulativeSchemaCreation.sql");

            var unguarded = Regex.Replace(body, @"WHEN\s*\(\(e\.max_bloat_ratio IS NULL\) OR \(e\.max_bloat_ratio\s*>\s*\([\d.]+\)::double precision\)\)\s*THEN", "WHEN true THEN");
            Assert.NotEqual(body, unguarded);
            Assert.False(PgstattupleOnlyInTheMeasuredBranch(unguarded));
            Assert.False(PgstattupleOnlyInTheMeasuredBranch(body + " UNION ALL SELECT * FROM public.pgstattuple('x'::regclass)"));
        }
    }
}
