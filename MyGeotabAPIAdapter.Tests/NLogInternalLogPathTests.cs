using System;
using System.IO;
using System.Xml.Linq;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Guards the internal log path in each application's nlog.config. NLog resolves a relative internal log path against
    /// the current directory, which for a Windows service is the system folder, while file targets resolve against the
    /// base directory. The internal log must name the base directory so that it lands beside the executable with the
    /// other logs.
    /// </summary>
    public class NLogInternalLogPathTests
    {
        internal static string SolutionDirectory()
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
        /// Asserts that the nlog.config in <paramref name="projectFolder"/> puts the internal log, named
        /// <paramref name="internalLogFileName"/>, in the base directory.
        /// </summary>
        internal static void AssertTheInternalLogIsInTheBaseDirectory(string projectFolder, string internalLogFileName)
        {
            var config = XDocument.Load(Path.Combine(SolutionDirectory(), projectFolder, "nlog.config"));
            var internalLogFile = (string)config.Root.Attribute("internalLogFile");
            Assert.Equal("${basedir}/" + internalLogFileName, internalLogFile);
        }

        [Theory]
        [InlineData("MyGeotabAPIAdapter", "LOG-MyGeotab_API_Adapter-internal.log")]
        [InlineData("GeotabDIGAdapter", "LOG-Geotab_DIG_Adapter-internal.log")]
        public void TheInternalLog_IsInTheBaseDirectory_NotTheCurrentOne(string projectFolder, string internalLogFileName)
        {
            AssertTheInternalLogIsInTheBaseDirectory(projectFolder, internalLogFileName);
        }
    }
}
