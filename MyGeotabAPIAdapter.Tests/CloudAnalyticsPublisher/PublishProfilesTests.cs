using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Guards the Cloud Analytics Publisher's four release platforms: a self-contained publish profile per platform,
    /// neither single-file nor trimmed, and every platform in the project's RuntimeIdentifiers. The profile names carry
    /// no dot, because the SDK reads anything after a dot in -p:PublishProfile=&lt;name&gt; as the file's extension: it then
    /// doesn't find the profile, warns (NETSDK1198) and publishes a framework-dependent build into the default folder.
    /// </summary>
    public class PublishProfilesTests
    {
        static readonly string[] Platforms = ["win-x64", "linux-x64", "osx-x64", "osx-arm64"];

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
        public void Project_ListsAllFourPlatformsInItsRuntimeIdentifiers()
        {
            var project = XDocument.Load(Path.Combine(PublisherProjectDirectory(), "MyGeotabAPIAdapter.CloudAnalyticsPublisher.csproj"));
            var runtimeIdentifiers = project.Descendants("RuntimeIdentifiers").Single().Value.Split(';').Select(rid => rid.Trim()).ToHashSet();
            Assert.Equal(Platforms.ToHashSet(), runtimeIdentifiers);
        }

        [Fact]
        public void Project_DoesNotReferenceTheAdaptersExecutable()
        {
            var project = XDocument.Load(Path.Combine(PublisherProjectDirectory(), "MyGeotabAPIAdapter.CloudAnalyticsPublisher.csproj"));
            var references = project.Descendants("ProjectReference").Select(element => Path.GetFileName((string)element.Attribute("Include"))).ToList();
            Assert.DoesNotContain("MyGeotabAPIAdapter.csproj", references);
            Assert.DoesNotContain("GeotabDIGAdapter.csproj", references);
        }

        [Theory]
        [InlineData("win-x64")]
        [InlineData("linux-x64")]
        [InlineData("osx-x64")]
        [InlineData("osx-arm64")]
        public void PublishProfile_IsSelfContainedForItsPlatformAndNamedWithoutADot(string platform)
        {
            var profileName = $"CloudAnalyticsPublisher_Release_SCD_Target_{platform}";
            Assert.DoesNotContain('.', profileName);
            var profilePath = Path.Combine(PublisherProjectDirectory(), "Properties", "PublishProfiles", profileName + ".pubxml");
            Assert.True(File.Exists(profilePath), $"Publish profile not found: {profilePath}");

            XNamespace msbuild = "http://schemas.microsoft.com/developer/msbuild/2003";
            var properties = XDocument.Load(profilePath).Descendants(msbuild + "PropertyGroup").Single();
            string Property(string name) => (string)properties.Element(msbuild + name);

            Assert.Equal(platform, Property("RuntimeIdentifier"));
            Assert.Equal("Release", Property("Configuration"));
            Assert.Equal("true", Property("SelfContained"));
            Assert.Equal("false", Property("PublishSingleFile"));
            Assert.Equal("false", Property("PublishTrimmed"));
            Assert.EndsWith($"CloudAnalyticsPublisher_SCD_{platform}", Property("PublishDir"));
        }

        [Fact]
        public void PublishProfiles_AreExactlyTheFourPlatforms()
        {
            var profiles = Directory.GetFiles(Path.Combine(PublisherProjectDirectory(), "Properties", "PublishProfiles"), "*.pubxml")
                .Select(Path.GetFileNameWithoutExtension)
                .ToHashSet();
            Assert.Equal(Platforms.Select(platform => $"CloudAnalyticsPublisher_Release_SCD_Target_{platform}").ToHashSet(), profiles);
        }
    }
}
