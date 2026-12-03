using Microsoft.Data.SqlClient;
using MyGeotabAPIAdapter.Database;
using Npgsql;
using NpgsqlTypes;
using System;
using System.Data;
using System.Data.Common;
using System.Linq;
using Xunit;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Unit tests for <see cref="GcapManifestEntry"/> and <see cref="GcapManifestWriter"/>, without a database. An entry
    /// must hold the widened bounds the Cloud Analytics Publisher reads, and must refuse a combination its class can't
    /// have. The writer's statement must need no right beyond INSERT (no RETURNING or OUTPUT, which
    /// <c>BaseRepository.InsertAsync</c> would add), and every parameter must carry an explicit type that keeps the
    /// widened values exactly. <see cref="GcapManifestWriterDatabaseTests"/> checks the same against real databases.
    /// </summary>
    public class GcapManifestWriterTests
    {
        static readonly GcapStream LogRecords = GcapStreamCatalog.GetByTableName("LogRecords2");
        static readonly GcapStream BinaryData = GcapStreamCatalog.GetByTableName("BinaryData2");
        static readonly GcapStream FaultDataLocations = GcapStreamCatalog.GetByTableName("FaultDataLocations2");
        static readonly GcapStream Trips = GcapStreamCatalog.GetByTableName("Trips2");
        static readonly GcapStream Devices = GcapStreamCatalog.GetByTableName("Devices2");

        static readonly DateTime T = new(2026, 10, 13, 12, 0, 0, DateTimeKind.Utc);
        static readonly DateTime SevenDigits = T.AddTicks(1_234_567);

        const string PostgreSqlColumns = "(\"TableName\", \"ServiceId\", \"EntryKind\", \"FeedVersion\", \"RecordCount\", \"StampMin\", \"StampMax\", \"BracketMin\", \"BracketMax\", \"KeyMin\", \"KeyMax\", \"LocatorKind\", \"Locator\")";
        const string SqlServerColumns = "([TableName], [ServiceId], [EntryKind], [FeedVersion], [RecordCount], [StampMin], [StampMax], [BracketMin], [BracketMax], [KeyMin], [KeyMax], [LocatorKind], [Locator])";

        static GcapManifestEntry InsertOnlyFeedEntry()
        {
            var choice = GcapLocatorChooser.ChooseForDeviceFeed(LogRecords, new[] { (7L, SevenDigits), (8L, SevenDigits.AddHours(-2)) });
            return GcapManifestEntry.ForInsertOnlyFeed(LogRecords, 12345, 2, SevenDigits, SevenDigits.AddSeconds(1), choice);
        }

        [Fact]
        public void ForInsertOnlyFeed_WidensTheStampsAndKeepsTheChoice()
        {
            var entry = InsertOnlyFeedEntry();

            Assert.Equal(GcapManifestEntry.BatchEntryKind, entry.EntryKind);
            Assert.Equal(12345, entry.FeedVersion);
            Assert.Equal(GcapTimeWidening.FloorToMicrosecond(SevenDigits), entry.StampMin);
            Assert.Equal(GcapTimeWidening.CeilingToMicrosecond(SevenDigits.AddSeconds(1)), entry.StampMax);
            Assert.Equal(GcapTimeWidening.FloorToMicrosecond(SevenDigits.AddHours(-2)), entry.KeyMin);
            Assert.Equal(GcapTimeWidening.CeilingToMicrosecond(SevenDigits), entry.KeyMax);
            Assert.Equal(GcapLocatorKind.WindowAndDeviceRanges, entry.Locator.Kind);
            Assert.Equal(GcapLocatorCodec.Encode(entry.Locator), entry.LocatorBytes);
            Assert.Null(entry.BracketMin);
        }

        [Fact]
        public void ForInsertOnlyFeed_WithALocatorItsPolicyDoesNotAllow_IsRefused()
        {
            var deviceRanges = new GcapLocatorChoice(T, T, GcapLocator.ForDeviceRanges(new[] { new GcapDeviceRange(1, T, T) }));
            var keys = new GcapLocatorChoice(T, T, GcapLocator.ForKeys(new[] { new GcapKey(Guid.NewGuid(), T) }));
            var none = new GcapLocatorChoice(T, T, GcapLocator.None);

            Assert.Throws<ArgumentException>(() => GcapManifestEntry.ForInsertOnlyFeed(BinaryData, 1, 1, T, T, deviceRanges));
            Assert.Throws<ArgumentException>(() => GcapManifestEntry.ForInsertOnlyFeed(LogRecords, 1, 1, T, T, keys));
            Assert.Throws<ArgumentException>(() => GcapManifestEntry.ForInsertOnlyFeed(LogRecords, 1, 1, T, T, none));
        }

        [Fact]
        public void ForLocationIntent_StampsBothEndsWithTheUpdateTimeAndWidensTheKeys()
        {
            var entry = GcapManifestEntry.ForLocationIntent(FaultDataLocations, 40, T.AddTicks(10), SevenDigits.AddDays(-1), SevenDigits);

            Assert.Equal(GcapManifestEntry.LocationIntentEntryKind, entry.EntryKind);
            Assert.Null(entry.FeedVersion);
            Assert.Equal(T.AddTicks(10), entry.StampMin);
            Assert.Equal(T.AddTicks(10), entry.StampMax);
            Assert.Equal(GcapTimeWidening.Floor(SevenDigits.AddDays(-1), GcapKeyPrecision.HundredMicroseconds), entry.KeyMin);
            Assert.Equal(GcapTimeWidening.Ceiling(SevenDigits, GcapKeyPrecision.HundredMicroseconds), entry.KeyMax);
            Assert.Equal(GcapLocatorKind.None, entry.Locator.Kind);
            Assert.Null(entry.LocatorBytes);
        }

        [Fact]
        public void ForLocationIntent_WithAnUpdateTimeThatIsNotAWholeMicrosecond_IsRefused()
        {
            // The publisher finds an intent's rows by equality with this stamp, so it must not be widened.
            var exception = Assert.Throws<ArgumentException>(() => GcapManifestEntry.ForLocationIntent(FaultDataLocations, 1, SevenDigits, T, T));

            Assert.Equal("updateDateTime", exception.ParamName);
        }

        [Fact]
        public void ForPartitionedUpsert_WidensStampsAndKeys()
        {
            var entry = GcapManifestEntry.ForPartitionedUpsert(Trips, 99, 3, SevenDigits, SevenDigits, SevenDigits.AddDays(-3), SevenDigits.AddDays(-2));

            Assert.Equal(GcapManifestEntry.BatchEntryKind, entry.EntryKind);
            Assert.Equal(99, entry.FeedVersion);
            Assert.Equal(GcapTimeWidening.FloorToMicrosecond(SevenDigits), entry.StampMin);
            Assert.Equal(GcapTimeWidening.CeilingToMicrosecond(SevenDigits), entry.StampMax);
            Assert.Equal(GcapTimeWidening.FloorToMicrosecond(SevenDigits.AddDays(-3)), entry.KeyMin);
            Assert.Equal(GcapTimeWidening.CeilingToMicrosecond(SevenDigits.AddDays(-2)), entry.KeyMax);
            Assert.Equal(GcapLocatorKind.None, entry.Locator.Kind);
        }

        [Fact]
        public void ForReference_OnARefresh_StartsTheBracketASecondBeforeTheRefresh()
        {
            var refresh = GcapManifestEntry.ForReference(Devices, 5, SevenDigits, SevenDigits, SevenDigits.AddMinutes(1));
            var merge = GcapManifestEntry.ForReference(Devices, 5, SevenDigits, SevenDigits, null);

            Assert.Equal(GcapTimeWidening.FloorToMicrosecond(SevenDigits.AddMinutes(1).AddSeconds(-1)), refresh.BracketMin);
            Assert.Null(merge.BracketMin);
            Assert.Null(refresh.KeyMin);
            Assert.Null(refresh.KeyMax);
            Assert.Null(refresh.FeedVersion);
        }

        [Fact]
        public void Factories_WithAStreamOfAnotherClass_AreRefused()
        {
            var choice = new GcapLocatorChoice(T, T, GcapLocator.Window);

            Assert.Throws<ArgumentException>(() => GcapManifestEntry.ForInsertOnlyFeed(Trips, 1, 1, T, T, choice));
            Assert.Throws<ArgumentException>(() => GcapManifestEntry.ForLocationIntent(LogRecords, 1, T, T, T));
            Assert.Throws<ArgumentException>(() => GcapManifestEntry.ForPartitionedUpsert(Devices, 1, 1, T, T, T, T));
            Assert.Throws<ArgumentException>(() => GcapManifestEntry.ForReference(Trips, 1, T, T, null));
        }

        [Fact]
        public void Factories_WithRangesThatEndBeforeTheyStartOrANegativeCount_AreRefused()
        {
            Assert.Throws<ArgumentException>(() => GcapManifestEntry.ForPartitionedUpsert(Trips, 1, 1, T, T.AddTicks(-1), T, T));
            Assert.Throws<ArgumentException>(() => GcapManifestEntry.ForPartitionedUpsert(Trips, 1, 1, T, T, T, T.AddTicks(-1)));
            Assert.Throws<ArgumentOutOfRangeException>(() => GcapManifestEntry.ForReference(Devices, -1, T, T, null));
        }

        [Fact]
        public void InsertSql_OnPostgreSql_NamesItsColumnsAndReturnsNothing()
        {
            var command = Populate(DataAccessProviderType.PostgreSQL, InsertOnlyFeedEntry());

            Assert.Equal(
                $"INSERT INTO gcap.\"BatchManifest\" {PostgreSqlColumns} VALUES (@TableName, @ServiceId, @EntryKind, @FeedVersion, @RecordCount, @StampMin, @StampMax, @BracketMin, NULL, @KeyMin, @KeyMax, @LocatorKind, @Locator);",
                command.CommandText);
        }

        [Fact]
        public void InsertSql_OnSqlServer_NamesItsColumnsAndReturnsNothing()
        {
            var command = Populate(DataAccessProviderType.SQLServer, InsertOnlyFeedEntry());

            Assert.Equal(
                $"INSERT INTO [gcap].[BatchManifest] {SqlServerColumns} VALUES (@TableName, @ServiceId, @EntryKind, @FeedVersion, @RecordCount, @StampMin, @StampMax, @BracketMin, NULL, @KeyMin, @KeyMax, @LocatorKind, @Locator);",
                command.CommandText);
        }

        [Theory]
        [InlineData(DataAccessProviderType.PostgreSQL, "(clock_timestamp() AT TIME ZONE 'UTC') + INTERVAL '1 seconds'")]
        [InlineData(DataAccessProviderType.SQLServer, "DATEADD(SECOND, 1, SYSUTCDATETIME())")]
        public void InsertSql_OnARefresh_EndsTheBracketASecondAfterTheDatabasesClock(DataAccessProviderType providerType, string bracketMaxExpression)
        {
            var command = Populate(providerType, GcapManifestEntry.ForReference(Devices, 5, T, T, T));

            Assert.Contains($"@BracketMin, {bracketMaxExpression}, @KeyMin", command.CommandText);
        }

        [Theory]
        [InlineData(DataAccessProviderType.PostgreSQL)]
        [InlineData(DataAccessProviderType.SQLServer)]
        public void InsertSql_NeverAsksForTheRowBack(DataAccessProviderType providerType)
        {
            foreach (var entry in new[] { InsertOnlyFeedEntry(), GcapManifestEntry.ForReference(Devices, 5, T, T, T) })
            {
                var commandText = Populate(providerType, entry).CommandText;
                Assert.DoesNotContain("RETURNING", commandText, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("OUTPUT", commandText, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("SCOPE_IDENTITY", commandText, StringComparison.OrdinalIgnoreCase);
            }
        }

        [Theory]
        [InlineData(DataAccessProviderType.PostgreSQL)]
        [InlineData(DataAccessProviderType.SQLServer)]
        public void InsertParameters_EachHaveAPlaceholder(DataAccessProviderType providerType)
        {
            var command = Populate(providerType, InsertOnlyFeedEntry());

            Assert.Equal(12, command.Parameters.Count);
            foreach (DbParameter parameter in command.Parameters)
            {
                Assert.Contains($"@{parameter.ParameterName.TrimStart('@')},", command.CommandText.Replace(");", ","));
            }
        }

        [Fact]
        public void InsertParameters_OnPostgreSql_AreTypedTimestampsWithUnspecifiedKind()
        {
            var entry = InsertOnlyFeedEntry();
            var parameters = Populate(DataAccessProviderType.PostgreSQL, entry).Parameters.Cast<NpgsqlParameter>().ToDictionary(parameter => parameter.ParameterName);

            Assert.Equal(NpgsqlDbType.Varchar, parameters["TableName"].NpgsqlDbType);
            Assert.Equal(NpgsqlDbType.Varchar, parameters["ServiceId"].NpgsqlDbType);
            Assert.Equal(NpgsqlDbType.Smallint, parameters["EntryKind"].NpgsqlDbType);
            Assert.Equal(NpgsqlDbType.Bigint, parameters["FeedVersion"].NpgsqlDbType);
            Assert.Equal(NpgsqlDbType.Integer, parameters["RecordCount"].NpgsqlDbType);
            Assert.Equal(NpgsqlDbType.Smallint, parameters["LocatorKind"].NpgsqlDbType);
            Assert.Equal(NpgsqlDbType.Bytea, parameters["Locator"].NpgsqlDbType);
            foreach (var (name, expected) in new[] { ("StampMin", entry.StampMin), ("StampMax", entry.StampMax), ("KeyMin", entry.KeyMin.Value), ("KeyMax", entry.KeyMax.Value) })
            {
                Assert.Equal(NpgsqlDbType.Timestamp, parameters[name].NpgsqlDbType);
                var value = Assert.IsType<DateTime>(parameters[name].Value);
                Assert.Equal(expected.Ticks, value.Ticks);
                Assert.Equal(DateTimeKind.Unspecified, value.Kind);
            }
            Assert.Equal(NpgsqlDbType.Timestamp, parameters["BracketMin"].NpgsqlDbType);
            Assert.Equal(DBNull.Value, parameters["BracketMin"].Value);
            Assert.Equal(entry.LocatorBytes, parameters["Locator"].Value);
        }

        [Fact]
        public void InsertParameters_OnSqlServer_AreDateTime2WithSevenDigits()
        {
            var entry = InsertOnlyFeedEntry();
            var parameters = Populate(DataAccessProviderType.SQLServer, entry).Parameters.Cast<SqlParameter>().ToDictionary(parameter => parameter.ParameterName);

            Assert.Equal(SqlDbType.NVarChar, parameters["@TableName"].SqlDbType);
            Assert.Equal(100, parameters["@TableName"].Size);
            Assert.Equal(SqlDbType.NVarChar, parameters["@ServiceId"].SqlDbType);
            Assert.Equal(50, parameters["@ServiceId"].Size);
            Assert.Equal(SqlDbType.SmallInt, parameters["@EntryKind"].SqlDbType);
            Assert.Equal(SqlDbType.BigInt, parameters["@FeedVersion"].SqlDbType);
            Assert.Equal(SqlDbType.Int, parameters["@RecordCount"].SqlDbType);
            Assert.Equal(SqlDbType.SmallInt, parameters["@LocatorKind"].SqlDbType);
            Assert.Equal(SqlDbType.VarBinary, parameters["@Locator"].SqlDbType);
            Assert.Equal(-1, parameters["@Locator"].Size);
            foreach (var name in new[] { "@StampMin", "@StampMax", "@BracketMin", "@KeyMin", "@KeyMax" })
            {
                Assert.Equal(SqlDbType.DateTime2, parameters[name].SqlDbType);
                Assert.Equal(7, parameters[name].Scale);
            }
            Assert.Equal(entry.StampMin, parameters["@StampMin"].Value);
            Assert.Equal(DBNull.Value, parameters["@BracketMin"].Value);
        }

        [Fact]
        public void InsertParameters_ForAReferenceMerge_SendNullKeysAndLocator()
        {
            var entry = GcapManifestEntry.ForReference(Devices, 5, T, T, null);

            foreach (var providerType in new[] { DataAccessProviderType.PostgreSQL, DataAccessProviderType.SQLServer })
            {
                var parameters = Populate(providerType, entry).Parameters.Cast<DbParameter>().ToDictionary(parameter => parameter.ParameterName.TrimStart('@'));
                Assert.Equal(DBNull.Value, parameters["KeyMin"].Value);
                Assert.Equal(DBNull.Value, parameters["KeyMax"].Value);
                Assert.Equal(DBNull.Value, parameters["FeedVersion"].Value);
                Assert.Equal(DBNull.Value, parameters["Locator"].Value);
                Assert.Equal((short)0, parameters["LocatorKind"].Value);
            }
        }

        [Fact]
        public void DatabaseUtcNowSql_ReadsTheClockAtTheMomentOfTheCall()
        {
            Assert.Equal("SELECT clock_timestamp() AT TIME ZONE 'UTC';", GcapManifestWriter.GetDatabaseUtcNowSql(DataAccessProviderType.PostgreSQL));
            Assert.Equal("SELECT SYSUTCDATETIME();", GcapManifestWriter.GetDatabaseUtcNowSql(DataAccessProviderType.SQLServer));
        }

        [Fact]
        public void UnsupportedProvider_IsRefused()
        {
            Assert.Throws<NotSupportedException>(() => GcapManifestWriter.GetDatabaseUtcNowSql(DataAccessProviderType.NullValue));
            Assert.Throws<NotSupportedException>(() => Populate(DataAccessProviderType.NullValue, InsertOnlyFeedEntry()));
        }

        static DbCommand Populate(DataAccessProviderType providerType, GcapManifestEntry entry)
        {
            DbCommand command = providerType == DataAccessProviderType.SQLServer ? new SqlCommand() : new NpgsqlCommand();
            GcapManifestWriter.PopulateInsertCommand(command, null, providerType, entry, 30);
            Assert.Equal(30, command.CommandTimeout);
            return command;
        }
    }
}
