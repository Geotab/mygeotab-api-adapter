using Dapper;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// <c>gcap</c>'s PostgreSQL identities hand out one value at a time (<c>CACHE 1</c>). A larger cache gives each session
    /// its own block of values, so a stream's later batch, written on another connection, could take a lower id than an
    /// earlier one, and the Cloud Analytics Publisher, which reads each stream in id order, would pass it by. SQL Server's
    /// identity values come from one counter per table, so the check is PostgreSQL's alone. Opt-in: see
    /// <see cref="GcapDatabaseTestSupport"/>.
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public class GcapIdentityCacheDatabaseTests
    {
        [Fact]
        public async Task OnPostgreSql_EveryGcapIdentity_CachesOneValue()
        {
            await using var connection = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync("PostgreSQL");

            var identities = (await connection.QueryAsync<(string TableName, long CacheSize)>(
                "SELECT c.table_name::text, s.seqcache FROM information_schema.columns c "
                + "JOIN pg_sequence s ON s.seqrelid = pg_get_serial_sequence(quote_ident(c.table_schema) || '.' || quote_ident(c.table_name), c.column_name)::regclass "
                + "WHERE c.table_schema = 'gcap' AND c.is_identity = 'YES' ORDER BY c.table_name;")).ToList();

            Assert.Equal(new[] { "BatchManifest", "MiddlewareVersionInfo", "PendingFile", "PurgeSummary", "WriterGap" }, identities.Select(identity => identity.TableName));
            Assert.All(identities, identity => Assert.True(identity.CacheSize == 1, $"{identity.TableName}'s identity caches {identity.CacheSize} values."));
        }
    }
}
