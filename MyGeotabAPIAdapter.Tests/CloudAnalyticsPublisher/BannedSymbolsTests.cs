using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Guards the Cloud Analytics Publisher's clock rule: every clock read and every wait goes through the injected
    /// TimeProvider, so tests can move the clock and the wall clock's steps can't shorten a measured duration. The
    /// BannedApiAnalyzers enforce it at build time from BannedSymbols.txt, with RS0030 an error; these tests keep the list
    /// and the wiring from being dropped.
    /// </summary>
    public class BannedSymbolsTests
    {
        static readonly string[] RequiredBannedSymbols =
        [
            // Clocks and zones.
            "P:System.DateTime.Now",
            "P:System.DateTime.UtcNow",
            "P:System.DateTime.Today",
            "P:System.DateTimeOffset.Now",
            "P:System.DateTimeOffset.UtcNow",
            "P:System.Environment.TickCount",
            "P:System.Environment.TickCount64",
            "M:System.DateTime.ToLocalTime",
            "M:System.DateTime.ToUniversalTime",
            "M:System.DateTimeOffset.ToLocalTime",
            "M:System.DateTimeOffset.ToUniversalTime",
            "P:System.DateTimeOffset.LocalDateTime",
            "P:System.TimeZoneInfo.Local",
            "M:System.TimeZoneInfo.ConvertTimeToUtc(System.DateTime)",
            // Conversions that apply the local offset.
            "M:System.DateTimeOffset.#ctor(System.DateTime)",
            "M:System.DateTimeOffset.op_Implicit(System.DateTime)~System.DateTimeOffset",
            // Waits and timers that keep time behind the provider's back.
            "M:System.Threading.Tasks.Task.Delay(System.Int32)",
            "M:System.Threading.Tasks.Task.Delay(System.TimeSpan)",
            "M:System.Threading.Tasks.Task.Delay(System.Int32,System.Threading.CancellationToken)",
            "M:System.Threading.Tasks.Task.Delay(System.TimeSpan,System.Threading.CancellationToken)",
            "M:System.Threading.Tasks.Task.WaitAsync(System.TimeSpan)",
            "M:System.Threading.Tasks.Task.WaitAsync(System.TimeSpan,System.Threading.CancellationToken)",
            "M:System.Threading.Tasks.Task`1.WaitAsync(System.TimeSpan)",
            "M:System.Threading.Tasks.Task`1.WaitAsync(System.TimeSpan,System.Threading.CancellationToken)",
            "M:System.Threading.CancellationTokenSource.#ctor(System.Int32)",
            "M:System.Threading.CancellationTokenSource.#ctor(System.TimeSpan)",
            "M:System.Threading.CancellationTokenSource.CancelAfter(System.Int32)",
            "M:System.Threading.CancellationTokenSource.CancelAfter(System.TimeSpan)",
            "M:System.Threading.PeriodicTimer.#ctor(System.TimeSpan)",
            "M:System.Threading.Thread.Sleep(System.Int32)",
            "M:System.Threading.Thread.Sleep(System.TimeSpan)",
            "T:System.Threading.Timer",
            "T:System.Timers.Timer",
            "T:System.Diagnostics.Stopwatch",
        ];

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
        public void BannedSymbols_ListsEveryClockReadConversionWaitAndTimerTheDesignBans()
        {
            var bannedSymbols = File.ReadAllLines(Path.Combine(PublisherProjectDirectory(), "BannedSymbols.txt"))
                .Where(line => string.IsNullOrWhiteSpace(line) == false)
                .Select(line => line.Split(';')[0].Trim())
                .ToHashSet(StringComparer.Ordinal);

            var missing = RequiredBannedSymbols.Where(symbol => bannedSymbols.Contains(symbol) == false).ToList();
            Assert.True(missing.Count == 0, $"BannedSymbols.txt doesn't ban: {string.Join(", ", missing)}");
        }

        [Fact]
        public void BannedSymbols_BansEveryPublicConstructorOfTheStockS3Client()
        {
            var bannedSymbols = File.ReadAllLines(Path.Combine(PublisherProjectDirectory(), "BannedSymbols.txt"))
                .Where(line => string.IsNullOrWhiteSpace(line) == false)
                .Select(line => line.Split(';')[0].Trim())
                .ToHashSet(StringComparer.Ordinal);

            // The stock client's S3 retry policy looks a bucket's region up over plain HTTP after any 400; the publisher
            // builds PublisherS3Client instead, and the build refuses the stock one. Every public constructor, by its
            // documentation id, from the SDK's own type.
            var constructors = typeof(Amazon.S3.AmazonS3Client).GetConstructors().Select(DocumentationId).ToList();
            Assert.Equal(12, constructors.Count);
            var missing = constructors.Where(symbol => bannedSymbols.Contains(symbol) == false).ToList();
            Assert.True(missing.Count == 0, $"BannedSymbols.txt doesn't ban: {string.Join(", ", missing)}");
        }

        static string DocumentationId(System.Reflection.ConstructorInfo constructor)
        {
            var parameters = constructor.GetParameters();
            return parameters.Length == 0
                ? $"M:{constructor.DeclaringType.FullName}.#ctor"
                : $"M:{constructor.DeclaringType.FullName}.#ctor({string.Join(",", parameters.Select(parameter => parameter.ParameterType.FullName))})";
        }

        [Fact]
        public void BannedSymbols_EveryEntryCarriesAMessage()
        {
            var entriesWithoutMessage = File.ReadAllLines(Path.Combine(PublisherProjectDirectory(), "BannedSymbols.txt"))
                .Where(line => string.IsNullOrWhiteSpace(line) == false)
                .Where(line => line.Contains(';') == false || string.IsNullOrWhiteSpace(line[(line.IndexOf(';') + 1)..]))
                .ToList();
            Assert.Empty(entriesWithoutMessage);
        }

        [Fact]
        public void Project_RunsTheBannedApiAnalyzersOverBannedSymbolsAndFailsTheBuildOnABannedCall()
        {
            var project = XDocument.Load(Path.Combine(PublisherProjectDirectory(), "MyGeotabAPIAdapter.CloudAnalyticsPublisher.csproj"));

            var analyzer = project.Descendants("PackageReference").SingleOrDefault(element => (string)element.Attribute("Include") == "Microsoft.CodeAnalysis.BannedApiAnalyzers");
            Assert.NotNull(analyzer);
            Assert.Contains("analyzers", (string)analyzer.Element("IncludeAssets") ?? "");
            Assert.Equal("all", (string)analyzer.Element("PrivateAssets"));

            Assert.Contains(project.Descendants("AdditionalFiles"), element => (string)element.Attribute("Include") == "BannedSymbols.txt");

            var warningsAsErrors = project.Descendants("WarningsAsErrors").Select(element => element.Value).ToList();
            Assert.Contains(warningsAsErrors, value => value.Split(';').Select(code => code.Trim()).Contains("RS0030"));
        }
    }
}
