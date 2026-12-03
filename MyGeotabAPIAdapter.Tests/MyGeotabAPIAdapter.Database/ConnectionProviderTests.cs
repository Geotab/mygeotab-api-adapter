using MyGeotabAPIAdapter.Database.DataAccess;
using Npgsql;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The command timeout <see cref="ConnectionProvider"/> gives a PostgreSQL connection: Npgsql applies it to the start of a
    /// COPY and to each commit and rollback, which have no timeout of their own, so it is raised to the longest any database
    /// command is given - but never lowered, and never set where the connection string asks for no limit.
    /// </summary>
    public class ConnectionProviderTests
    {
        const string PostgreSQLConnectionString = "Server=localhost;Port=5432;Database=geotabadapterdb;User Id=geotabadapter_client;Password=p@ssw0rd!";

        static NpgsqlConnectionStringBuilder Parse(string connectionString) => new(connectionString);

        [Fact]
        public void APostgreSQLConnectionWithTheDefaultTimeout_GetsTheLongestTimeout_AndKeepsEverythingElse()
        {
            var result = Parse(ConnectionProvider.ConnectionStringWithCommandTimeout(PostgreSQLConnectionString, true));
            var original = Parse(PostgreSQLConnectionString);

            Assert.Equal(DatabaseResilienceHelper.MaxTimeoutSeconds, result.CommandTimeout);
            Assert.Equal(original.Host, result.Host);
            Assert.Equal(original.Port, result.Port);
            Assert.Equal(original.Database, result.Database);
            Assert.Equal(original.Username, result.Username);
            Assert.Equal(original.Password, result.Password);
        }

        [Fact]
        public void APostgreSQLConnectionWithAShorterTimeout_GetsTheLongestTimeout()
        {
            var result = Parse(ConnectionProvider.ConnectionStringWithCommandTimeout($"{PostgreSQLConnectionString};Command Timeout=45;Maximum Pool Size=20", true));

            Assert.Equal(DatabaseResilienceHelper.MaxTimeoutSeconds, result.CommandTimeout);
            Assert.Equal(20, result.MaxPoolSize);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(3600)]
        [InlineData(7200)]
        public void APostgreSQLConnectionWithNoLimitOrALongerTimeout_IsLeftAsItIs(int commandTimeoutSeconds)
        {
            var connectionString = $"{PostgreSQLConnectionString};Command Timeout={commandTimeoutSeconds}";

            Assert.Equal(connectionString, ConnectionProvider.ConnectionStringWithCommandTimeout(connectionString, true));
        }

        [Fact]
        public void ASqlServerConnection_IsLeftAsItIs()
        {
            const string sqlServerConnectionString = "Server=myserver;Database=geotabadapterdb;User Id=geotabadapter_client;Password=secret;MultipleActiveResultSets=True;TrustServerCertificate=True";

            Assert.Equal(sqlServerConnectionString, ConnectionProvider.ConnectionStringWithCommandTimeout(sqlServerConnectionString, false));
        }
    }
}
