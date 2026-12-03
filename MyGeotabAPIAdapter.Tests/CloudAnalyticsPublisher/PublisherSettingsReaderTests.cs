using Microsoft.Extensions.Configuration;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Startup;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Xunit;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The publisher's settings: every rule of the settings section, each problem naming its key, every problem reported
    /// at once, unknown keys refused rather than silently defaulted, the invariant culture for numbers and dates, and the
    /// connection string never repeated in a message.
    /// </summary>
    public class PublisherSettingsReaderTests
    {
        const string ConnectionString = "Host=db.example;Database=geotabadapterdb;Username=geotabpublisher_client;Password=Secret-Value-7";
        static readonly string ExecutableDirectory = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "publisher-tests", "bin"));
        static readonly string RootPath = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "publisher-tests", "out"));

        /// <summary>
        /// A complete, valid configuration: a PostgreSQL database and a local destination, everything else at its default.
        /// </summary>
        static Dictionary<string, string> ValidSettings() => new()
        {
            ["DatabaseSettings:DatabaseProviderType"] = "PostgreSQL",
            ["DatabaseSettings:DatabaseConnectionString"] = ConnectionString,
            ["PublisherSettings:Destination:Type"] = "Local",
            ["PublisherSettings:Destination:Local:RootPath"] = RootPath,
        };

        static PublisherSettings Read(Dictionary<string, string> settings)
        {
            return PublisherSettingsReader.Read(new ConfigurationBuilder().AddInMemoryCollection(settings).Build(), ExecutableDirectory);
        }

        static Dictionary<string, string> With(params (string Key, string Value)[] changes)
        {
            var settings = ValidSettings();
            foreach (var (key, value) in changes)
            {
                if (value == null)
                {
                    settings.Remove(key);
                }
                else
                {
                    settings[key] = value;
                }
            }
            return settings;
        }

        static IReadOnlyList<string> Problems(Dictionary<string, string> settings)
        {
            var exception = Assert.Throws<StartupRefusedException>(() => Read(settings));
            Assert.All(exception.Problems, problem => Assert.DoesNotContain("Secret-Value-7", problem));
            Assert.DoesNotContain("Secret-Value-7", exception.Message);
            return exception.Problems;
        }

        static string SingleProblem(Dictionary<string, string> settings)
        {
            return Assert.Single(Problems(settings));
        }

        static string ShippedSettingsPath()
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory != null && File.Exists(Path.Combine(directory.FullName, "MyGeotabAPIAdapter.sln")) == false)
            {
                directory = directory.Parent;
            }
            Assert.True(directory != null, $"Could not find MyGeotabAPIAdapter.sln above {AppContext.BaseDirectory}.");
            return Path.Combine(directory.FullName, "MyGeotabAPIAdapter.CloudAnalyticsPublisher", "appsettings.json");
        }

        [Fact]
        public void Read_ShippedSettingsWithTheRootSet_GivesEveryDefault()
        {
            var configuration = new ConfigurationBuilder()
                .AddJsonFile(ShippedSettingsPath())
                .AddInMemoryCollection(new Dictionary<string, string> { ["PublisherSettings:Destination:Local:RootPath"] = RootPath })
                .Build();

            var settings = PublisherSettingsReader.Read(configuration, ExecutableDirectory);

            Assert.Equal(DataAccessProviderType.SQLServer, settings.DatabaseProviderType);
            Assert.False(settings.DisableMachineNameValidation);
            Assert.Null(settings.ConfirmNewGeneration);
            Assert.Equal(new DestinationSettings(DestinationType.Local, null, null, new LocalDestinationSettings(RootPath)), settings.Destination);
            Assert.Equal(29, settings.Tables.Count);
            Assert.All(settings.Tables.Values, Assert.True);
            Assert.Equal((60, 128), (settings.Files.MaxFileDelaySeconds, settings.Files.TargetFileSizeMB));
            Assert.Empty(settings.Files.TableOverrides);
            Assert.Equal(new Dictionary<string, int> { ["DeviceStatusInfo2"] = 60, ["DutyStatusAvailabilities2"] = 60, ["DiagnosticIds2"] = 1440, ["DefectSeverities2"] = 10080, ["RepairStatuses2"] = 10080 }, settings.Snapshots.IntervalMinutes);
            Assert.Equal(0, settings.Snapshots.ReferenceSnapshotIntervalMinutes);
            Assert.Equal(new InitialExportSettings(ExportStart.All, false, TimeSpan.FromHours(6), 60), settings.InitialExport);
            Assert.False(settings.Reexport.IgnoredWithoutRequestId);
            Assert.Equal(10000, settings.MaxRowsPerSecond);
            Assert.Null(settings.Reexport.RequestId);
            Assert.Empty(settings.Reexport.Tables);
            Assert.Equal(ExportStart.All, settings.Reexport.From);
            Assert.Equal(30, settings.RepairLookbackDays);
            Assert.Equal(Path.Combine(ExecutableDirectory, "work"), settings.WorkingDirectory);
        }

        [Fact]
        public void Read_ShippedSettingsAsShipped_RefusesTheRootsPlaceholder()
        {
            var configuration = new ConfigurationBuilder().AddJsonFile(ShippedSettingsPath()).Build();
            var exception = Assert.Throws<StartupRefusedException>(() => PublisherSettingsReader.Read(configuration, ExecutableDirectory));
            var problem = Assert.Single(exception.Problems);
            Assert.Contains("PublisherSettings:Destination:Local:RootPath", problem);
            Assert.Contains("placeholder", problem);
        }

        [Fact]
        public void Read_ValidSettings_GiveTheDefaults()
        {
            var settings = Read(ValidSettings());
            Assert.Equal(DataAccessProviderType.PostgreSQL, settings.DatabaseProviderType);
            Assert.Equal(ConnectionString, settings.DatabaseConnectionString);
            Assert.Equal(DestinationType.Local, settings.Destination.Type);
        }

        [Theory]
        [InlineData(null, "DatabaseSettings:DatabaseProviderType is required")]
        [InlineData("Oracle", "DatabaseSettings:DatabaseProviderType is 'Oracle'")]
        [InlineData("NullValue", "DatabaseSettings:DatabaseProviderType is 'NullValue'")]
        [InlineData("1", "DatabaseSettings:DatabaseProviderType is '1'")]
        public void Read_RefusesAProviderTypeThatIsNotPostgreSqlOrSqlServer(string value, string expected)
        {
            Assert.StartsWith(expected, SingleProblem(With(("DatabaseSettings:DatabaseProviderType", value))));
        }

        [Theory]
        [InlineData("sqlserver", DataAccessProviderType.SQLServer)]
        [InlineData(" PostgreSQL ", DataAccessProviderType.PostgreSQL)]
        public void Read_AcceptsTheProviderTypeWithoutRegardToCase(string value, DataAccessProviderType expected)
        {
            Assert.Equal(expected, Read(With(("DatabaseSettings:DatabaseProviderType", value))).DatabaseProviderType);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("   ")]
        public void Read_RefusesAMissingConnectionString(string value)
        {
            Assert.StartsWith("DatabaseSettings:DatabaseConnectionString is required", SingleProblem(With(("DatabaseSettings:DatabaseConnectionString", value))));
        }

        [Fact]
        public void Read_ReportsEveryProblemAtOnceAndNeverTheConnectionString()
        {
            var problems = Problems(With(
                ("PublisherSettings:Files:TargetFileSizeMB", "2048"),
                ("PublisherSettings:Tables:NoSuchTable2", "true"),
                ("PublisherSettings:Runs:MaxRowsPerSecond", "fast")));
            Assert.Equal(3, problems.Count);
            Assert.Contains(problems, problem => problem.StartsWith("PublisherSettings:Files:TargetFileSizeMB is '2048'"));
            Assert.Contains(problems, problem => problem.StartsWith("PublisherSettings:Tables:NoSuchTable2"));
            Assert.Contains(problems, problem => problem.StartsWith("PublisherSettings:Runs:MaxRowsPerSecond is 'fast'"));
        }

        [Theory]
        [InlineData(null, "PublisherSettings:Destination:Type is required")]
        [InlineData("GCS", "PublisherSettings:Destination:Type is 'GCS'")]
        [InlineData("Local,S3", "PublisherSettings:Destination:Type is 'Local,S3'")]
        public void Read_RefusesADestinationTypeThatIsNotS3AdlsGen2OrLocal(string value, string expected)
        {
            var problem = SingleProblem(With(("PublisherSettings:Destination:Type", value)));
            Assert.StartsWith(expected, problem);
            Assert.Contains("'S3', 'AdlsGen2', 'Local'", problem);
        }

        [Fact]
        public void Read_S3_NeedsTheBucketAndTheRegion()
        {
            var problems = Problems(With(("PublisherSettings:Destination:Type", "S3")));
            Assert.Equal(2, problems.Count);
            Assert.StartsWith("PublisherSettings:Destination:S3:Bucket is required when PublisherSettings:Destination:Type is S3", problems[0]);
            Assert.StartsWith("PublisherSettings:Destination:S3:Region is required when PublisherSettings:Destination:Type is S3", problems[1]);
        }

        [Fact]
        public void Read_S3_ReadsItsSettingsAndIgnoresTheOtherTypes()
        {
            var settings = Read(With(
                ("PublisherSettings:Destination:Type", "s3"),
                ("PublisherSettings:Destination:S3:Bucket", "my-bucket"),
                ("PublisherSettings:Destination:S3:Region", "eu-west-1"),
                ("PublisherSettings:Destination:S3:Prefix", "adapter/db1"),
                ("PublisherSettings:Destination:S3:Profile", "publisher"),
                ("PublisherSettings:Destination:AdlsGen2:AccountName", "<AccountName>"),
                ("PublisherSettings:Destination:Local:RootPath", "not a path")));
            Assert.Equal(new DestinationSettings(DestinationType.S3, new S3DestinationSettings("my-bucket", "adapter/db1", "eu-west-1", "publisher"), null, null), settings.Destination);
        }

        [Theory]
        [InlineData("adapter//db1")]
        [InlineData("adapter/./db1")]
        public void Read_S3_RefusesAPrefixThatIsNotOne(string prefix)
        {
            var problem = SingleProblem(With(
                ("PublisherSettings:Destination:Type", "S3"),
                ("PublisherSettings:Destination:S3:Bucket", "my-bucket"),
                ("PublisherSettings:Destination:S3:Region", "eu-west-1"),
                ("PublisherSettings:Destination:S3:Prefix", prefix)));
            Assert.StartsWith($"PublisherSettings:Destination:S3:Prefix is '{prefix}'", problem);
        }

        [Fact]
        public void Read_S3_RefusesTheShippedPlaceholders()
        {
            var problems = Problems(With(
                ("PublisherSettings:Destination:Type", "S3"),
                ("PublisherSettings:Destination:S3:Bucket", "<Bucket>"),
                ("PublisherSettings:Destination:S3:Region", "<Region>")));
            Assert.Equal(2, problems.Count);
            Assert.All(problems, problem => Assert.Contains("still holds the placeholder", problem));
        }

        [Fact]
        public void Read_AdlsGen2_NeedsTheAccountTheFileSystemAndTheCredential()
        {
            var problems = Problems(With(("PublisherSettings:Destination:Type", "AdlsGen2")));
            Assert.Equal(3, problems.Count);
            Assert.StartsWith("PublisherSettings:Destination:AdlsGen2:AccountName is required", problems[0]);
            Assert.StartsWith("PublisherSettings:Destination:AdlsGen2:FileSystem is required", problems[1]);
            Assert.StartsWith("PublisherSettings:Destination:AdlsGen2:Credential is required", problems[2]);
        }

        [Fact]
        public void Read_AdlsGen2_ReadsItsSettings()
        {
            var clientId = "3f0c6a8e-2b7d-4d1c-9a55-0e4b1c2d3e4f";
            var settings = Read(With(
                ("PublisherSettings:Destination:Type", "AdlsGen2"),
                ("PublisherSettings:Destination:AdlsGen2:AccountName", "contosolake"),
                ("PublisherSettings:Destination:AdlsGen2:FileSystem", "adapter"),
                ("PublisherSettings:Destination:AdlsGen2:Directory", "db1"),
                ("PublisherSettings:Destination:AdlsGen2:Credential", "workloadidentity"),
                ("PublisherSettings:Destination:AdlsGen2:ManagedIdentityClientId", clientId),
                ("PublisherSettings:Destination:AdlsGen2:DfsEndpoint", "https://contosolake.dfs.core.usgovcloudapi.net"),
                ("PublisherSettings:Destination:AdlsGen2:BlobEndpoint", "https://contosolake.blob.core.usgovcloudapi.net"),
                ("PublisherSettings:Destination:AdlsGen2:AuthorityHost", "https://login.microsoftonline.us")));
            var adls = settings.Destination.AdlsGen2;
            Assert.Equal(("contosolake", "adapter", "db1", AdlsGen2Credential.WorkloadIdentity, clientId), (adls.AccountName, adls.FileSystem, adls.Directory, adls.Credential, adls.ManagedIdentityClientId));
            Assert.Equal(new Uri("https://contosolake.dfs.core.usgovcloudapi.net"), adls.DfsEndpoint);
            Assert.Equal(new Uri("https://login.microsoftonline.us"), adls.AuthorityHost);
        }

        [Theory]
        [InlineData("PublisherSettings:Destination:AdlsGen2:Credential", "SharedKey", "PublisherSettings:Destination:AdlsGen2:Credential is 'SharedKey'")]
        [InlineData("PublisherSettings:Destination:AdlsGen2:ManagedIdentityClientId", "my-identity", "PublisherSettings:Destination:AdlsGen2:ManagedIdentityClientId is 'my-identity'")]
        [InlineData("PublisherSettings:Destination:AdlsGen2:DfsEndpoint", "http://contosolake.dfs.core.windows.net", "PublisherSettings:Destination:AdlsGen2:DfsEndpoint: the value given isn't an absolute https:// address")]
        [InlineData("PublisherSettings:Destination:AdlsGen2:BlobEndpoint", "contosolake.blob.core.windows.net", "PublisherSettings:Destination:AdlsGen2:BlobEndpoint: the value given isn't an absolute https:// address")]
        [InlineData("PublisherSettings:Destination:AdlsGen2:Directory", "adapter//db1", "PublisherSettings:Destination:AdlsGen2:Directory is 'adapter//db1'")]
        [InlineData("PublisherSettings:Destination:AdlsGen2:Directory", "adapter/../db1", "PublisherSettings:Destination:AdlsGen2:Directory is 'adapter/../db1'")]
        public void Read_AdlsGen2_RefusesAValueOfTheWrongForm(string key, string value, string expected)
        {
            var settings = With(
                ("PublisherSettings:Destination:Type", "AdlsGen2"),
                ("PublisherSettings:Destination:AdlsGen2:AccountName", "contosolake"),
                ("PublisherSettings:Destination:AdlsGen2:FileSystem", "adapter"),
                ("PublisherSettings:Destination:AdlsGen2:Credential", "ManagedIdentity"));
            settings[key] = value;
            Assert.StartsWith(expected, SingleProblem(settings));
        }

        static Dictionary<string, string> AdlsGen2With(string key, string value)
        {
            var settings = With(
                ("PublisherSettings:Destination:Type", "AdlsGen2"),
                ("PublisherSettings:Destination:AdlsGen2:AccountName", "contosolake"),
                ("PublisherSettings:Destination:AdlsGen2:FileSystem", "adapter"),
                ("PublisherSettings:Destination:AdlsGen2:Credential", "ManagedIdentity"));
            settings[key] = value;
            return settings;
        }

        [Theory]
        [InlineData("PublisherSettings:Destination:AdlsGen2:BlobEndpoint", "https://acct.blob.core.windows.net/?sv=1&sig=S3CR3T")]
        [InlineData("PublisherSettings:Destination:AdlsGen2:DfsEndpoint", "https://user:Pa55@acct.dfs.core.windows.net")]
        [InlineData("PublisherSettings:Destination:AdlsGen2:AuthorityHost", "https://login.microsoftonline.com/#frag")]
        public void Read_AdlsGen2_RefusesAnEndpointWithAUserNameAQueryOrAFragment_WithoutRepeatingIt(string key, string value)
        {
            var problem = SingleProblem(AdlsGen2With(key, value));
            Assert.StartsWith($"{key} holds a user name, password, query string or fragment.", problem);
            Assert.All(new[] { "S3CR3T", "Pa55", "sig=", "#frag" }, secret => Assert.DoesNotContain(secret, problem));
        }

        [Fact]
        public void Read_AdlsGen2_RefusesAnEndpointThatIsNotAnAddress_WithoutRepeatingIt()
        {
            var problem = SingleProblem(AdlsGen2With("PublisherSettings:Destination:AdlsGen2:BlobEndpoint", "acct.blob.core.windows.net/?sv=1&sig=S3CR3T"));
            Assert.StartsWith("PublisherSettings:Destination:AdlsGen2:BlobEndpoint: the value given isn't an absolute https:// address", problem);
            Assert.DoesNotContain("S3CR3T", problem);
            Assert.DoesNotContain("sig=", problem);
        }

        [Theory]
        [InlineData("my account")]
        [InlineData("ab")]
        [InlineData("abcdefghijklmnopqrstuvwxy")]
        [InlineData("ContosoLake")]
        public void Read_AdlsGen2_RefusesAnAccountNameOutsideAzuresRules(string value)
        {
            Assert.Equal($"PublisherSettings:Destination:AdlsGen2:AccountName is '{value}'; it must be the storage account's name: 3 to 24 lowercase letters and digits.", SingleProblem(AdlsGen2With("PublisherSettings:Destination:AdlsGen2:AccountName", value)));
        }

        [Theory]
        [InlineData("Ab")]
        [InlineData("a--b")]
        [InlineData("-ab")]
        [InlineData("ab-")]
        [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
        public void Read_AdlsGen2_RefusesAFileSystemNameOutsideAzuresRules(string value)
        {
            Assert.Equal($"PublisherSettings:Destination:AdlsGen2:FileSystem is '{value}'; it must be the file system's name: 3 to 63 lowercase letters, digits and hyphens, starting and ending with a letter or digit, with no two hyphens in a row.", SingleProblem(AdlsGen2With("PublisherSettings:Destination:AdlsGen2:FileSystem", value)));
        }

        [Theory]
        [InlineData("gcapfakeaccount", "analytics")]
        [InlineData("abc", "a-b-c")]
        [InlineData("abcdefghijklmnopqrstuvwx", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
        public void Read_AdlsGen2_AcceptsNamesWithinAzuresRules(string accountName, string fileSystem)
        {
            var settings = AdlsGen2With("PublisherSettings:Destination:AdlsGen2:AccountName", accountName);
            settings["PublisherSettings:Destination:AdlsGen2:FileSystem"] = fileSystem;
            var adls = Read(settings).Destination.AdlsGen2;
            Assert.Equal((accountName, fileSystem), (adls.AccountName, adls.FileSystem));
        }

        [Theory]
        [InlineData(null, "is required when PublisherSettings:Destination:Type is Local")]
        [InlineData("<RootPath>", "still holds the placeholder")]
        [InlineData("relative/folder", "it must be a full path")]
        public void Read_Local_NeedsAFullRootPath(string value, string expected)
        {
            var problem = SingleProblem(With(("PublisherSettings:Destination:Local:RootPath", value)));
            Assert.StartsWith("PublisherSettings:Destination:Local:RootPath", problem);
            Assert.Contains(expected, problem);
        }

        [Fact]
        public void Read_Tables_SwitchesNamedTablesMatchedWithoutRegardToCaseAndLeavesTheRestOn()
        {
            var settings = Read(With(("PublisherSettings:Tables:logrecords2", "false"), ("PublisherSettings:Tables:Trips2", "False"), ("PublisherSettings:Tables:Devices2", "true")));
            Assert.False(settings.Tables["LogRecords2"]);
            Assert.False(settings.Tables["Trips2"]);
            Assert.True(settings.Tables["Devices2"]);
            Assert.Equal(27, settings.Tables.Values.Count(value => value));
        }

        [Theory]
        [InlineData("PublisherSettings:Tables:EntityMetadata2", "false", "PublisherSettings:Tables:EntityMetadata2: 'EntityMetadata2' isn't one of the published tables.")]
        [InlineData("PublisherSettings:Tables:LogRecords2", "no", "PublisherSettings:Tables:LogRecords2 is 'no'; it must be true or false.")]
        [InlineData("PublisherSettings:Tables:LogRecords2", "1", "PublisherSettings:Tables:LogRecords2 is '1'; it must be true or false.")]
        public void Read_Tables_RefusesAnUnknownTableOrAValueThatIsNotABoolean(string key, string value, string expected)
        {
            Assert.Equal(expected, SingleProblem(With((key, value))));
        }

        [Theory]
        [InlineData("PublisherSettings:Files:TargetFileSizeMB", "1025", "PublisherSettings:Files:TargetFileSizeMB is '1025'; it must be a whole number from 1 to 1024.")]
        [InlineData("PublisherSettings:Files:TargetFileSizeMB", "0", "PublisherSettings:Files:TargetFileSizeMB is '0'; it must be a whole number from 1 to 1024.")]
        [InlineData("PublisherSettings:Files:TargetFileSizeMB", "128.5", "PublisherSettings:Files:TargetFileSizeMB is '128.5'; it must be a whole number from 1 to 1024.")]
        [InlineData("PublisherSettings:Files:MaxFileDelaySeconds", "3601", "PublisherSettings:Files:MaxFileDelaySeconds is '3601'; it must be a whole number from 1 to 3600.")]
        [InlineData("PublisherSettings:Files:MaxFileDelaySeconds", "-5", "PublisherSettings:Files:MaxFileDelaySeconds is '-5'; it must be a whole number from 1 to 3600.")]
        [InlineData("PublisherSettings:Files:TableOverrides:Trips2:TargetFileSizeMB", "4096", "PublisherSettings:Files:TableOverrides:Trips2:TargetFileSizeMB is '4096'; it must be a whole number from 1 to 1024.")]
        [InlineData("PublisherSettings:Files:TableOverrides:Trip2:TargetFileSizeMB", "64", "PublisherSettings:Files:TableOverrides:Trip2: 'Trip2' isn't one of the published tables.")]
        [InlineData("PublisherSettings:Runs:MaxRowsPerSecond", "0", "PublisherSettings:Runs:MaxRowsPerSecond is '0'; it must be a whole number from 1 to 10000000.")]
        [InlineData("PublisherSettings:Repairs:RepairLookbackDays", "3651", "PublisherSettings:Repairs:RepairLookbackDays is '3651'; it must be a whole number from 1 to 3650.")]
        [InlineData("PublisherSettings:InitialExport:WindowMaxMinutes", "1441", "PublisherSettings:InitialExport:WindowMaxMinutes is '1441'; it must be a whole number from 1 to 1440.")]
        public void Read_RefusesANumberOutOfRangeOrOfTheWrongKindRatherThanSubstitutingADefault(string key, string value, string expected)
        {
            Assert.Equal(expected, SingleProblem(With((key, value))));
        }

        [Fact]
        public void Read_Files_AcceptsTheLimitsAndAppliesEachTablesOverrides()
        {
            var settings = Read(With(
                ("PublisherSettings:Files:TargetFileSizeMB", "1024"),
                ("PublisherSettings:Files:MaxFileDelaySeconds", "1"),
                ("PublisherSettings:Files:TableOverrides:logrecords2:MaxFileDelaySeconds", "30"),
                ("PublisherSettings:Files:TableOverrides:Zones2:TargetFileSizeMB", "16")));
            Assert.Equal((30, 1024), (settings.Files.GetMaxFileDelaySeconds("LogRecords2"), settings.Files.GetTargetFileSizeMB("LogRecords2")));
            Assert.Equal((1, 16), (settings.Files.GetMaxFileDelaySeconds("Zones2"), settings.Files.GetTargetFileSizeMB("Zones2")));
            Assert.Equal((1, 1024), (settings.Files.GetMaxFileDelaySeconds("Trips2"), settings.Files.GetTargetFileSizeMB("Trips2")));
        }

        [Fact]
        public void Read_Files_RefusesATableDelayShorterThanTheGlobalOne_ButAcceptsAnEqualOne()
        {
            Assert.Equal(
                "PublisherSettings:Files:TableOverrides:logrecords2:MaxFileDelaySeconds is 59, below PublisherSettings:Files:MaxFileDelaySeconds (60): a table's delay can't be shorter than the cycles' cadence.",
                SingleProblem(With(("PublisherSettings:Files:TableOverrides:logrecords2:MaxFileDelaySeconds", "59"))));
            Assert.StartsWith(
                "PublisherSettings:Files:TableOverrides:Trips2:MaxFileDelaySeconds is 120, below PublisherSettings:Files:MaxFileDelaySeconds (300)",
                SingleProblem(With(("PublisherSettings:Files:MaxFileDelaySeconds", "300"), ("PublisherSettings:Files:TableOverrides:Trips2:MaxFileDelaySeconds", "120"))));

            var settings = Read(With(("PublisherSettings:Files:MaxFileDelaySeconds", "300"), ("PublisherSettings:Files:TableOverrides:Trips2:MaxFileDelaySeconds", "300")));
            Assert.Equal(300, settings.Files.GetMaxFileDelaySeconds("Trips2"));
        }

        [Fact]
        public void Read_Snapshots_AcceptsOnlyTheSnapshotTablesIntervals()
        {
            var problem = SingleProblem(With(("PublisherSettings:Snapshots:IntervalMinutes:Devices2", "60")));
            Assert.Equal("PublisherSettings:Snapshots:IntervalMinutes:Devices2: 'Devices2' can't be set here; the tables that can are DeviceStatusInfo2, DutyStatusAvailabilities2, DiagnosticIds2, DefectSeverities2, RepairStatuses2.", problem);

            var settings = Read(With(("PublisherSettings:Snapshots:IntervalMinutes:devicestatusinfo2", "15"), ("PublisherSettings:Snapshots:ReferenceSnapshotIntervalMinutes", "1440")));
            Assert.Equal(15, settings.Snapshots.IntervalMinutes["DeviceStatusInfo2"]);
            Assert.Equal(10080, settings.Snapshots.IntervalMinutes["RepairStatuses2"]);
            Assert.Equal(1440, settings.Snapshots.ReferenceSnapshotIntervalMinutes);

            Assert.StartsWith("PublisherSettings:Snapshots:IntervalMinutes:DiagnosticIds2 is '0'", SingleProblem(With(("PublisherSettings:Snapshots:IntervalMinutes:DiagnosticIds2", "0"))));
        }

        [Theory]
        [InlineData("All", ExportStartKind.All, null)]
        [InlineData("none", ExportStartKind.None, null)]
        [InlineData("2026-01-15", ExportStartKind.Date, "2026-01-15")]
        public void Read_InitialExportFrom_AcceptsAllNoneOrADate(string value, ExportStartKind kind, string date)
        {
            var from = Read(With(("PublisherSettings:InitialExport:From", value))).InitialExport.From;
            Assert.Equal(kind, from.Kind);
            Assert.Equal(date == null ? null : DateOnly.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture), from.Date);
        }

        [Theory]
        [InlineData("2026-02-30")]
        [InlineData("15/01/2026")]
        [InlineData("2026-1-5")]
        [InlineData("Yesterday")]
        public void Read_InitialExportFrom_RefusesAnythingElse(string value)
        {
            Assert.Equal($"PublisherSettings:InitialExport:From is '{value}'; it must be All, None or a date written yyyy-MM-dd.", SingleProblem(With(("PublisherSettings:InitialExport:From", value))));
        }

        [Theory]
        [InlineData("th-TH")]
        [InlineData("ar-SA")]
        [InlineData("fa-IR")]
        public void Read_DatesAndNumbers_AreReadTheSameWhateverTheHostsCulture(string cultureName)
        {
            var originalCulture = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = new CultureInfo(cultureName);
                var settings = Read(With(
                    ("PublisherSettings:InitialExport:From", "2026-01-15"),
                    ("PublisherSettings:Reexport:RequestId", "r1"),
                    ("PublisherSettings:Reexport:Tables:0", "Trips2"),
                    ("PublisherSettings:Reexport:From", "2025-12-31"),
                    ("PublisherSettings:InitialExport:WindowStartTimeUTC", "2020-06-23T22:30:00Z"),
                    ("PublisherSettings:Files:TargetFileSizeMB", "64")));
                Assert.Equal(new DateOnly(2026, 1, 15), settings.InitialExport.From.Date);
                Assert.Equal(new DateOnly(2025, 12, 31), settings.Reexport.From.Date);
                Assert.Equal(new TimeSpan(22, 30, 0), settings.InitialExport.WindowStartTimeOfDayUtc);
                Assert.Equal(64, settings.Files.TargetFileSizeMB);
            }
            finally
            {
                CultureInfo.CurrentCulture = originalCulture;
            }
        }

        [Theory]
        [InlineData("2020-06-23T06:00:00Z", 6, 0)]
        [InlineData("2020-06-23T06:00:00+02:00", 4, 0)]
        [InlineData("2020-06-23T23:45:00", 23, 45)]
        public void Read_WindowStart_IsTheUtcTimeOfDay(string value, int hours, int minutes)
        {
            var settings = Read(With(("PublisherSettings:InitialExport:EnableWindow", "true"), ("PublisherSettings:InitialExport:WindowStartTimeUTC", value)));
            Assert.True(settings.InitialExport.EnableWindow);
            Assert.Equal(new TimeSpan(hours, minutes, 0), settings.InitialExport.WindowStartTimeOfDayUtc);
        }

        [Fact]
        public void Read_WindowStart_IsRequiredWhenTheWindowIsOnAndMustParse()
        {
            Assert.StartsWith("PublisherSettings:InitialExport:WindowStartTimeUTC is required when PublisherSettings:InitialExport:EnableWindow is true", SingleProblem(With(("PublisherSettings:InitialExport:EnableWindow", "true"))));
            Assert.StartsWith("PublisherSettings:InitialExport:WindowStartTimeUTC is 'six'", SingleProblem(With(("PublisherSettings:InitialExport:WindowStartTimeUTC", "six"))));
        }

        [Fact]
        public void Read_Reexport_ReadsTheRequestWithItsTablesDeduplicatedUnderTheDatabasesSpelling()
        {
            var settings = Read(With(
                ("PublisherSettings:Reexport:RequestId", "2026-10-14-trips"),
                ("PublisherSettings:Reexport:Tables:0", "trips2"),
                ("PublisherSettings:Reexport:Tables:1", "Devices2"),
                ("PublisherSettings:Reexport:Tables:2", "TRIPS2"),
                ("PublisherSettings:Reexport:From", "2026-01-01")));
            Assert.Equal("2026-10-14-trips", settings.Reexport.RequestId);
            Assert.Equal(["Trips2", "Devices2"], settings.Reexport.Tables);
            Assert.Equal(new ExportStart(ExportStartKind.Date, new DateOnly(2026, 1, 1)), settings.Reexport.From);
        }

        [Fact]
        public void Read_Reexport_RefusesARequestWithoutTablesAnUnknownTableAnOverlongIdAndFromNone()
        {
            Assert.Equal("PublisherSettings:Reexport:Tables must name at least one table when PublisherSettings:Reexport:RequestId is set.", SingleProblem(With(("PublisherSettings:Reexport:RequestId", "r1"))));
            Assert.Equal("PublisherSettings:Reexport:Tables:0 is 'Trip2', which isn't one of the published tables.", SingleProblem(With(("PublisherSettings:Reexport:RequestId", "r1"), ("PublisherSettings:Reexport:Tables:0", "Trip2"), ("PublisherSettings:Reexport:Tables:1", "Trips2"))));
            Assert.Equal("PublisherSettings:Reexport:RequestId is 101 characters long; it may be at most 100.", SingleProblem(With(("PublisherSettings:Reexport:RequestId", new string('r', 101)), ("PublisherSettings:Reexport:Tables:0", "Trips2"))));
            Assert.Equal("PublisherSettings:Reexport:From is 'None'; it must be All or a date written yyyy-MM-dd.", SingleProblem(With(("PublisherSettings:Reexport:From", "None"))));
        }

        [Theory]
        [InlineData("PublisherSettings:Files:MaxFileDelaySecond", "30")]
        [InlineData("PublisherSettings:Destination:Local:Root", "C:/out")]
        [InlineData("PublisherSettings:Runs:RowsPerSecond", "10")]
        [InlineData("PublisherSettings:Throttle", "10")]
        public void Read_RefusesAKeyThePublisherDoesNotKnowRatherThanIgnoringIt(string key, string value)
        {
            Assert.Equal($"{key} isn't a setting the Cloud Analytics Publisher knows. Check its spelling and where it sits.", SingleProblem(With((key, value))));
        }

        [Fact]
        public void Read_RefusesASectionWhereAValueBelongsAndAValueWhereASectionBelongs()
        {
            Assert.Equal("PublisherSettings:Runs:MaxRowsPerSecond must be a single value, not a section.", SingleProblem(With(("PublisherSettings:Runs:MaxRowsPerSecond:Value", "10"))));
            Assert.Equal("PublisherSettings:Files must be a section, not a single value.", SingleProblem(With(("PublisherSettings:Files", "60"))));
            Assert.Equal("PublisherSettings:Reexport:Tables must be a list of table names, such as [\"LogRecords2\", \"Trips2\"].", SingleProblem(With(("PublisherSettings:Reexport:Tables:First", "Trips2"))));
        }

        [Fact]
        public void Read_MatchesKeysWithoutRegardToCaseAsConfigurationDoes()
        {
            var settings = Read(With(("publishersettings:files:targetfilesizemb", "32"), ("PUBLISHERSETTINGS:RUNS:MAXROWSPERSECOND", "500")));
            Assert.Equal((32, 500), (settings.Files.TargetFileSizeMB, settings.MaxRowsPerSecond));
        }

        [Fact]
        public void Read_WorkingDirectory_DefaultsBesideTheExecutableAndResolvesARelativePathThere()
        {
            Assert.Equal(Path.Combine(ExecutableDirectory, "work"), Read(ValidSettings()).WorkingDirectory);
            Assert.Equal(Path.Combine(ExecutableDirectory, "build", "files"), Read(With(("PublisherSettings:WorkingDirectory", Path.Combine("build", "files")))).WorkingDirectory);
            var absolute = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "publisher-work"));
            Assert.Equal(absolute, Read(With(("PublisherSettings:WorkingDirectory", absolute))).WorkingDirectory);
        }

        [Fact]
        public void Read_WorkingDirectory_IsRefusedAtOrInsideTheLocalRoot_ButASiblingSharingItsNamesStartIsNot()
        {
            foreach (var inside in new[] { RootPath, Path.Combine(RootPath, "work"), RootPath + Path.DirectorySeparatorChar })
            {
                var problem = SingleProblem(With(("PublisherSettings:WorkingDirectory", inside)));
                Assert.StartsWith($"PublisherSettings:WorkingDirectory ({Path.GetFullPath(inside)}) is inside the local destination's root ({RootPath}).", problem);
            }
            var sibling = Path.GetFullPath(Path.Combine(RootPath, "..", Path.GetFileName(RootPath) + "2", "work"));
            Assert.Equal(sibling, Read(With(("PublisherSettings:WorkingDirectory", sibling))).WorkingDirectory);
        }

        [Fact]
        public void Read_WorkingDirectory_InsideTheLocalRootSpelledInAnotherCase_IsRefusedExceptOnLinux()
        {
            var settings = With(("PublisherSettings:WorkingDirectory", Path.Combine(RootPath.ToUpperInvariant(), "work")));
            if (OperatingSystem.IsLinux())
            {
                Read(settings);
            }
            else
            {
                Assert.Contains("is inside the local destination's root", SingleProblem(settings));
            }
        }

        [Fact]
        public void Read_WorkingDirectory_UnderALocalRootSetForAnotherDestinationType_IsAccepted()
        {
            var settings = Read(With(
                ("PublisherSettings:Destination:Type", "S3"),
                ("PublisherSettings:Destination:S3:Bucket", "my-bucket"),
                ("PublisherSettings:Destination:S3:Region", "eu-west-1"),
                ("PublisherSettings:WorkingDirectory", Path.Combine(RootPath, "work"))));
            Assert.Equal(Path.Combine(RootPath, "work"), settings.WorkingDirectory);
        }

        [Theory]
        [InlineData(null, "Trips2", null, true)]
        [InlineData(null, null, "2026-01-01", true)]
        [InlineData(null, "Trips2", "All", true)]
        [InlineData(null, null, null, false)]
        [InlineData(null, null, "All", false)]
        [InlineData("r1", "Trips2", "2026-01-01", false)]
        public void Read_Reexport_FlagsTablesOrAStartGivenWithoutARequestId(string requestId, string table, string from, bool ignored)
        {
            var settings = Read(With(
                ("PublisherSettings:Reexport:RequestId", requestId),
                ("PublisherSettings:Reexport:Tables:0", table),
                ("PublisherSettings:Reexport:From", from)));
            Assert.Equal(ignored, settings.Reexport.IgnoredWithoutRequestId);
        }

        [Fact]
        public void Read_OverrideSettings_ReadTheMachineNameSwitchAndTheConfirmationCode()
        {
            var settings = Read(With(("OverrideSettings:DisableMachineNameValidation", "true"), ("OverrideSettings:ConfirmNewGeneration", "ABCD-1234")));
            Assert.True(settings.DisableMachineNameValidation);
            Assert.Equal("ABCD-1234", settings.ConfirmNewGeneration);
            Assert.StartsWith("OverrideSettings:DisableMachineNameValidation is 'yes'", SingleProblem(With(("OverrideSettings:DisableMachineNameValidation", "yes"))));
        }

        [Fact]
        public void DatabaseConfiguration_CarriesTheProviderTheConnectionStringAndTheStatementTimeout()
        {
            var configuration = new PublisherDatabaseConfiguration(Read(ValidSettings()));
            Assert.Equal("PostgreSQL", configuration.DatabaseProviderType);
            Assert.Equal(ConnectionString, configuration.DatabaseConnectionString);
            Assert.Equal(300, configuration.TimeoutSecondsForDatabaseTasks);
        }

        [Fact]
        public void Settings_NeverPrintTheConnectionString()
        {
            Assert.DoesNotContain("Secret-Value-7", Read(ValidSettings()).ToString());
        }
    }
}
