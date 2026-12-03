using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Tests covering how the Geotab DIG Adapter is packaged.
    /// </summary>
    public class DIGAdapterPackagingTests
    {
        /// <summary>
        /// The Geotab DIG Adapter must not reference the MyGeotab API Adapter application project. A publish with
        /// SelfContained set on the command line (as the release does) passes it on to a referenced application, which
        /// then builds for the build machine's runtime instead of the publish target's: the osx-arm64 package carried
        /// an x64 MyGeotabAPIAdapter.dll, and every package a Windows apphost and a win-x64 deps.json for the API
        /// Adapter. Set only in the publish profile, SelfContained made the publish fail with NETSDK1150. The DIG
        /// Adapter's deps.json lists every project it references, whether or not its code uses it, so this also catches
        /// a reference that is added back but not used.
        /// </summary>
        [Fact]
        public void DIGAdapter_DoesNotReferenceTheAPIAdapterApplication()
        {
            var depsJsonPath = Path.Combine(AppContext.BaseDirectory, "GeotabDIGAdapter.deps.json");
            Assert.True(File.Exists(depsJsonPath), $"'{depsJsonPath}' was not found.");

            using var depsJson = JsonDocument.Parse(File.ReadAllText(depsJsonPath));
            var libraryNames = depsJson.RootElement.GetProperty("libraries").EnumerateObject()
                .Select(library => library.Name.Split('/')[0])
                .ToList();

            Assert.Contains("GeotabDIGAdapter", libraryNames);
            Assert.DoesNotContain("MyGeotabAPIAdapter", libraryNames);
        }
    }
}
