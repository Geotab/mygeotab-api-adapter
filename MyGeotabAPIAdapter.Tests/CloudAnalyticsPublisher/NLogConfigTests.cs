using System;
using System.IO;
using System.Xml.Linq;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Guards the Cloud Analytics Publisher's nlog.config: NLog resolves a relative internal log path against the current
    /// directory, which for a Windows service is the system folder, so the internal log must name the base directory.
    /// </summary>
    public class NLogConfigTests
    {
        static string PublisherProjectDirectory()
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory != null && File.Exists(Path.Combine(directory.FullName, "MyGeotabAPIAdapter.sln")) == false)
            {
                directory = directory.Parent;
            }
            Assert.True(directory != null, $"Could not find MyGeotabAPIAdapter.sln above {AppContext.BaseDirectory}.");
            return Path.Combine(directory.FullName, "MyGeotabAPIAdapter.CloudAnalyticsPublisher");
        }

        [Fact]
        public void TheInternalLog_IsInTheBaseDirectory_NotTheCurrentOne()
        {
            var config = XDocument.Load(Path.Combine(PublisherProjectDirectory(), "nlog.config"));
            var internalLogFile = (string)config.Root.Attribute("internalLogFile");
            Assert.NotNull(internalLogFile);
            Assert.StartsWith("${basedir}/", internalLogFile, StringComparison.Ordinal);
        }
    }
}
