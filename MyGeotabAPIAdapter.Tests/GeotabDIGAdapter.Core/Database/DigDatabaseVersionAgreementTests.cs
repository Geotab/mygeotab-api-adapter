using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Unit tests asserting that the Geotab DIG Adapter's database version agrees everywhere it is written: the version the
    /// adapter requires (<c>RequiredDIGAdapterDatabaseVersion</c> in <c>DIGAdapterDatabaseValidator</c>), the version row
    /// each cumulative schema script records, and the version row the last upgrade script on each provider records.
    /// <para>
    /// The adapter refuses to start unless the database's latest version row equals the version it requires, exactly, on
    /// both providers. A cumulative script or an upgrade script that records any other version therefore installs or
    /// upgrades a database the adapter then refuses, which a review of the schema change alone does not reveal.
    /// </para>
    /// <para>
    /// The upgrade scripts are discovered by the rule the install-path checks use: a four-part version segment after the
    /// provider prefix, excluding the initial schema script, ordered by version. The last one must be named for the version
    /// it records - the validator's file-name rule - and must require the version the script before it records.
    /// </para>
    /// </summary>
    public class DigDatabaseVersionAgreementTests
    {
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

        static string ScriptsFolder(string provider) => Path.Combine(RepositoryRoot(), "GeotabDIGAdapter", "Scripts", provider, "v2");

        static string ReadScript(string provider, string fileName)
        {
            var path = Path.Combine(ScriptsFolder(provider), fileName);
            Assert.True(File.Exists(path), $"Schema script not found: {path}");
            return File.ReadAllText(path).Replace("\r\n", "\n");
        }

        static string Prefix(string provider) => provider == "SQLServer" ? "MSSQL" : "PG";

        static string CumulativeScript(string provider) => $"{Prefix(provider)}_CumulativeSchemaCreation.sql";

        /// <summary>
        /// The four-part version in a script's file name, as a comparable value.
        /// </summary>
        static Version FileNameVersion(string fileName) => Version.Parse(fileName.Split('_')[1]);

        /// <summary>
        /// The upgrade scripts of one provider in the order they are run: a four-part version segment after the prefix, not
        /// the initial schema script, ordered by version.
        /// </summary>
        static List<string> UpgradeChain(string provider)
        {
            var rule = new Regex(@"^" + Prefix(provider) + @"_[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+_.*\.sql$", RegexOptions.IgnoreCase);
            return Directory.GetFiles(ScriptsFolder(provider))
                .Select(path => Path.GetFileName(path))
                .Where(name => rule.IsMatch(name) && name.EndsWith("_InitialSchemaCreation.sql", StringComparison.Ordinal) == false)
                .OrderBy(FileNameVersion)
                .ToList();
        }

        static string InitialScript(string provider)
        {
            var rule = new Regex(@"^" + Prefix(provider) + @"_[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+_InitialSchemaCreation\.sql$");
            var names = Directory.GetFiles(ScriptsFolder(provider)).Select(path => Path.GetFileName(path)).Where(name => rule.IsMatch(name)).ToList();
            Assert.True(names.Count == 1, $"Expected exactly one {Prefix(provider)} initial schema script, found {names.Count}.");
            return names[0];
        }

        /// <summary>
        /// The version the adapter requires, read from the validator's source, as the database setup tooling reads it.
        /// </summary>
        static string RequiredVersion()
        {
            var path = Path.Combine(RepositoryRoot(), "GeotabDIGAdapter.Core", "Database", "DIGAdapterDatabaseValidator.cs");
            Assert.True(File.Exists(path), $"Validator source not found: {path}");
            var matches = Regex.Matches(File.ReadAllText(path), @"const string RequiredDIGAdapterDatabaseVersion = ""([0-9.]+)"";");
            Assert.True(matches.Count == 1, $"Expected exactly one RequiredDIGAdapterDatabaseVersion constant in {path}, found {matches.Count}.");
            return matches[0].Groups[1].Value;
        }

        /// <summary>
        /// The version row a script records: the literal in its one INSERT into MiddlewareVersionInfo, or, where that INSERT
        /// reads the PostgreSQL upgrade scripts' temporary table, the literal inserted into that table.
        /// </summary>
        static string RecordedVersion(string provider, string fileName)
        {
            var script = ReadScript(provider, fileName);
            var table = provider == "SQLServer" ? @"\[gda\]\.\[MiddlewareVersionInfo\]" : @"gda\.""MiddlewareVersionInfo""";
            var inserts = Regex.Matches(script, @"^INSERT INTO " + table + @"\s[^;]*;", RegexOptions.Multiline);
            Assert.True(inserts.Count == 1, $"Expected exactly one INSERT INTO MiddlewareVersionInfo in {fileName}, found {inserts.Count}.");
            var insert = inserts[0].Value;

            var literal = Regex.Match(insert, @"\bVALUES\s*\(\s*'([0-9.]+)'");
            if (literal.Success)
            {
                return literal.Groups[1].Value;
            }
            Assert.True(provider == "PostgreSQL" && Regex.IsMatch(insert, @"SELECT\s+""UpgradeDatabaseVersion"".*FROM\s+""TMP_UpgradeDatabaseVersionTable""", RegexOptions.Singleline),
                $"The INSERT INTO MiddlewareVersionInfo in {fileName} neither records a literal version nor reads TMP_UpgradeDatabaseVersionTable:\n{insert}");
            var tmp = Regex.Matches(script, @"^INSERT INTO ""TMP_UpgradeDatabaseVersionTable"" VALUES \('([0-9.]+)'\);", RegexOptions.Multiline);
            Assert.True(tmp.Count == 1, $"Expected exactly one INSERT INTO TMP_UpgradeDatabaseVersionTable in {fileName}, found {tmp.Count}.");
            return tmp[0].Groups[1].Value;
        }

        /// <summary>
        /// The starting version an upgrade script requires.
        /// </summary>
        static string RequiredStartingVersion(string provider, string fileName)
        {
            var script = ReadScript(provider, fileName);
            var pattern = provider == "SQLServer"
                ? @"DECLARE @RequiredStartingDatabaseVersion VARCHAR\(50\) = '([0-9.]+)';"
                : @"required_starting_database_version TEXT DEFAULT '([0-9.]+)';";
            var matches = Regex.Matches(script, pattern);
            Assert.True(matches.Count == 1, $"Expected exactly one required starting version in {fileName}, found {matches.Count}.");
            return matches[0].Groups[1].Value;
        }

        public static TheoryData<string> Providers => new()
        {
            { "SQLServer" },
            { "PostgreSQL" },
        };

        [Theory]
        [MemberData(nameof(Providers))]
        public void TheCumulativeScriptRecordsTheRequiredVersion(string provider)
        {
            Assert.Equal(RequiredVersion(), RecordedVersion(provider, CumulativeScript(provider)));
        }

        [Theory]
        [MemberData(nameof(Providers))]
        public void TheLastUpgradeScriptRecordsTheRequiredVersion_AndIsNamedForIt(string provider)
        {
            var chain = UpgradeChain(provider);
            Assert.NotEmpty(chain);
            var last = chain[^1];

            var recorded = RecordedVersion(provider, last);

            Assert.Equal(RequiredVersion(), recorded);
            Assert.Equal(recorded, last.Split('_')[1]);
        }

        [Theory]
        [MemberData(nameof(Providers))]
        public void TheLastUpgradeScriptRequiresThePreviousScriptsVersion(string provider)
        {
            var chain = UpgradeChain(provider);
            Assert.NotEmpty(chain);
            var last = chain[^1];
            var previous = chain.Count > 1 ? chain[^2] : InitialScript(provider);

            Assert.Equal(RecordedVersion(provider, previous), RequiredStartingVersion(provider, last));
        }
    }
}
