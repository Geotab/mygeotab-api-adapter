using System;
using System.IO;
using System.Text.RegularExpressions;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The Geotab DIG Adapter's PostgreSQL partition functions, spManageDigPartitions and spRetireDigPartitions, are defined
    /// twice: in PG_CumulativeSchemaCreation.sql, which a new installation runs, and in PG_5.3.0.0_Upgrade.sql, which brings
    /// an existing database to the same version. Each definition is one block, from the DROP FUNCTION of the function's
    /// two-argument version to the REVOKE that ends it, the comment between them included, and the two copies of each block
    /// must be the same, line endings aside: any other difference makes an upgraded database's function differ from a
    /// freshly installed one's.
    /// </summary>
    public class DigPartitionFunctionScriptTests
    {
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
        /// The block that defines the named function: from the line that drops its two-argument version to the end of the
        /// REVOKE on its three-argument version.
        /// </summary>
        static string ReadBlock(string fileName, string functionName, string twoArgumentSignature, string threeArgumentSignature)
        {
            var script = ReadScript(fileName);
            var pattern = @"^DROP FUNCTION IF EXISTS gda\.""" + functionName + @"""\(" + Regex.Escape(twoArgumentSignature) + @"\);\n"
                + @".*?"
                + @"^REVOKE ALL ON FUNCTION gda\.""" + functionName + @"""\(" + Regex.Escape(threeArgumentSignature) + @"\)\n    FROM PUBLIC;$";
            var matches = Regex.Matches(script, pattern, RegexOptions.Singleline | RegexOptions.Multiline);
            Assert.True(matches.Count == 1, $"Expected exactly one block for gda.{functionName} in {fileName}, from DROP FUNCTION IF EXISTS of its two-argument version to the REVOKE on its three-argument version; found {matches.Count}.");
            return matches[0].Value;
        }

        public static TheoryData<string, string, string> Functions => new()
        {
            { "spManageDigPartitions", "timestamp without time zone, text", "timestamp without time zone, text, integer" },
            { "spRetireDigPartitions", "timestamp without time zone, boolean", "timestamp without time zone, boolean, integer" },
        };

        [Theory]
        [MemberData(nameof(Functions))]
        public void TheUpgradeScriptsBlock_IsTheCumulativeScripts(string functionName, string twoArgumentSignature, string threeArgumentSignature)
        {
            var cumulative = ReadBlock(CumulativeScript, functionName, twoArgumentSignature, threeArgumentSignature);
            var upgrade = ReadBlock(UpgradeScript, functionName, twoArgumentSignature, threeArgumentSignature);

            Assert.Equal(cumulative, upgrade);
        }

        /// <summary>
        /// Each block defines exactly one function, the three-argument one, and nothing else: no second CREATE, and no
        /// statement that would leave the two-argument version in place.
        /// </summary>
        [Theory]
        [MemberData(nameof(Functions))]
        public void TheBlock_CreatesOnlyTheThreeArgumentFunction(string functionName, string twoArgumentSignature, string threeArgumentSignature)
        {
            var block = ReadBlock(CumulativeScript, functionName, twoArgumentSignature, threeArgumentSignature);

            Assert.Single(Regex.Matches(block, @"^CREATE OR REPLACE FUNCTION ", RegexOptions.Multiline));
            Assert.Matches(new Regex(@"^CREATE OR REPLACE FUNCTION gda\.""" + functionName + @"""\(", RegexOptions.Multiline), block);
            Assert.Single(Regex.Matches(block, @"^DROP FUNCTION ", RegexOptions.Multiline));
        }
    }
}
