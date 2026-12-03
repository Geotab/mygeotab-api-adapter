using Moq;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Logging;
using System;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Unit tests for <see cref="GcapDatabaseValidator"/>'s choice of the current gcap version. Each upgrade script adds
    /// a version row, and the newest is chosen explicitly (by RecordCreationTimeUtc, then id, as the upgrade scripts'
    /// version guards and the DIG Adapter's validator choose it); picking the wrong row would refuse a correct database
    /// or accept a stale one.
    /// </summary>
    public class GcapDatabaseValidatorTests
    {
        static readonly DateTime T = new(2026, 10, 13, 12, 0, 0, DateTimeKind.Unspecified);

        static DbGcapMiddlewareVersionInfo Row(long id, string version, DateTime created)
        {
            return new DbGcapMiddlewareVersionInfo { id = id, DatabaseVersion = version, RecordCreationTimeUtc = created };
        }

        [Fact]
        public void CheckVersion_WithOneRowAtTheRequiredVersion_ReturnsIt()
        {
            var row = Row(1, GcapDatabaseValidator.RequiredGcapDatabaseVersion, T);

            Assert.Same(row, GcapDatabaseValidator.CheckVersion(new[] { row }));
        }

        [Fact]
        public void CheckVersion_ChoosesTheNewestRowByCreationTime_NotById()
        {
            // Listed newest first, so neither the read's order nor the id picks the right row.
            var rows = new[] { Row(2, GcapDatabaseValidator.RequiredGcapDatabaseVersion, T), Row(5, "5.2.0.0", T.AddDays(-1)) };

            Assert.Equal(2, GcapDatabaseValidator.CheckVersion(rows).id);
        }

        [Fact]
        public void CheckVersion_WithEqualCreationTimes_ChoosesTheHigherId()
        {
            var rows = new[] { Row(4, GcapDatabaseValidator.RequiredGcapDatabaseVersion, T), Row(3, "5.2.0.0", T) };

            Assert.Equal(4, GcapDatabaseValidator.CheckVersion(rows).id);
        }

        [Fact]
        public void CheckVersion_WhenTheNewestRowHoldsAnotherVersion_ThrowsNamingBoth()
        {
            var rows = new[] { Row(1, GcapDatabaseValidator.RequiredGcapDatabaseVersion, T), Row(2, "5.4.0.0", T.AddHours(1)) };

            var exception = Assert.Throws<Exception>(() => GcapDatabaseValidator.CheckVersion(rows));

            Assert.Contains("'5.4.0.0'", exception.Message);
            Assert.Contains($"'{GcapDatabaseValidator.RequiredGcapDatabaseVersion}'", exception.Message);
        }

        [Theory]
        [InlineData("5.3.0")]
        [InlineData("5.3.0.0 ")]
        [InlineData("")]
        public void CheckVersion_RequiresAnExactMatch(string version)
        {
            Assert.Throws<Exception>(() => GcapDatabaseValidator.CheckVersion(new[] { Row(1, version, T) }));
        }

        [Fact]
        public void CheckVersion_WithNoRows_ThrowsNamingTheTable()
        {
            var exception = Assert.Throws<Exception>(() => GcapDatabaseValidator.CheckVersion(Array.Empty<DbGcapMiddlewareVersionInfo>()));

            Assert.Contains("'gcap.MiddlewareVersionInfo'", exception.Message);
        }

        [Theory]
        [InlineData("PostgreSQL/v2/PG_CumulativeSchemaCreation.sql", @"INSERT INTO gcap\.""MiddlewareVersionInfo"" \(""DatabaseVersion"", ""RecordCreationTimeUtc""\)\s+VALUES \('(?<version>[^']+)'")]
        [InlineData("SQLServer/v2/MSSQL_CumulativeSchemaCreation.sql", @"INSERT INTO \[gcap\]\.\[MiddlewareVersionInfo\] \(\[DatabaseVersion\], \[RecordCreationTimeUtc\]\)\s+VALUES \(N'(?<version>[^']+)'")]
        public void RequiredGcapDatabaseVersion_IsTheVersionEachCumulativeScriptInstalls(string scriptPath, string versionInsertPattern)
        {
            // Each cumulative script seeds its version row with a literal, so a release that changes gcap must change the
            // scripts and this constant together, or a fresh install refuses to start.
            var script = File.ReadAllText(Path.Combine(FindScriptsFolder(), scriptPath));

            var versionInserts = Regex.Matches(script, versionInsertPattern);

            var versionInsert = Assert.Single(versionInserts);
            Assert.Equal(GcapDatabaseValidator.RequiredGcapDatabaseVersion, versionInsert.Groups["version"].Value);
        }

        /// <summary>
        /// Returns the Cloud Analytics Publisher's Scripts folder, found by walking up from the test binaries to the
        /// solution's folder.
        /// </summary>
        static string FindScriptsFolder()
        {
            for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
            {
                var scripts = Path.Combine(directory.FullName, "MyGeotabAPIAdapter.CloudAnalyticsPublisher", "Scripts");
                if (Directory.Exists(scripts))
                {
                    return scripts;
                }
            }
            throw new DirectoryNotFoundException($"No MyGeotabAPIAdapter.CloudAnalyticsPublisher/Scripts folder above {AppContext.BaseDirectory}.");
        }
    }

    /// <summary>
    /// Runs <see cref="GcapDatabaseValidator"/> against real databases, through the same repository read the adapter and
    /// the publisher use: the schema-qualified table name must resolve on both engines (PostgreSQL folds an unquoted
    /// name to lower case). Opt-in: see <see cref="GcapDatabaseTestSupport"/>.
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public class GcapDatabaseValidatorDatabaseTests
    {
        sealed class TestConnectionInfoContainer(ConnectionInfo adapterDatabaseConnectionInfo) : IAdapterDatabaseConnectionInfoContainer
        {
            public ConnectionInfo AdapterDatabaseConnectionInfo { get; } = adapterDatabaseConnectionInfo;
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task ValidateDatabaseVersion_OnAFreshGcapInstall_Passes(string provider)
        {
            await using (await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider))
            {
            }
            var connectionInfo = new ConnectionInfo(GcapDatabaseTestSupport.ConnectionStringOrSkip(provider), provider, Databases.AdapterDatabase, 30);
            var context = new GenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>(new AdapterDatabaseUnitOfWorkContext(new TestConnectionInfoContainer(connectionInfo)));
            var exceptionHelper = new Mock<IExceptionHelper>();

            new GcapDatabaseValidator(exceptionHelper.Object, context).ValidateDatabaseVersion();

            exceptionHelper.VerifyNoOtherCalls();
        }
    }
}
