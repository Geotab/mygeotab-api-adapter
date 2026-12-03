using Moq;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.EntityPersisters;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Helpers;
using MyGeotabAPIAdapter.Logging;
using MyGeotabAPIAdapter.Services;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Runs the tests of <see cref="DatabaseMaintenanceService2ObjectNameTests"/> alone. Their assertions read the log lines
    /// that <see cref="DatabaseMaintenanceService2"/> writes through its own logger, which every instance of the service
    /// shares, and the completion line of a run names no object; another test class running the service at the same time
    /// could add a completion line of its own.
    /// </summary>
    [CollectionDefinition(nameof(DatabaseMaintenanceService2ObjectNameTestCollection), DisableParallelization = true)]
    public class DatabaseMaintenanceService2ObjectNameTestCollection
    {
    }

    /// <summary>
    /// Level 1 and Level 2 database maintenance meeting a table or index whose name can't safely be placed in a maintenance
    /// statement. A maintenance statement names its table or index in the SQL text itself, since an identifier can't be a
    /// parameter, so the service checks each name first: a schema, table or index name may hold only the unaccented
    /// letters A-Z and a-z, digits, underscores and hyphens, and must begin with a letter or underscore. One such name, of a table or index that the
    /// customer created in the adapter's schema, used to fail the whole run, on every run, so every object after it in the
    /// view's order went unmaintained until it was renamed or dropped. Now the run skips that object with a warning naming
    /// it, maintains the rest, succeeds, and counts the skipped objects in its completion line; and an object with such a
    /// name that needs no maintenance is passed over without a word, as before.
    /// <para>
    /// The service is given the real <see cref="StringHelper"/>, and its maintenance view repositories and statement
    /// repository are swapped for mocks: each view returns the odd-named object's row first, then a plain-named one's, and
    /// the statement repository records each statement. The log lines are read through <see cref="LogLineCapture"/>. The
    /// class runs in a collection of its own, alone (see <see cref="DatabaseMaintenanceService2ObjectNameTestCollection"/>),
    /// so the completion line read is this run's; the warnings are matched by the object names, which only these tests use.
    /// A failing assertion on a run's success shows the exceptions the run logged.
    /// </para>
    /// </summary>
    [Collection(nameof(DatabaseMaintenanceService2ObjectNameTestCollection))]
    public class DatabaseMaintenanceService2ObjectNameTests
    {
        /// <summary>
        /// The maintenance paths: Level 1 and Level 2, on each engine.
        /// </summary>
        public enum MaintenancePath
        {
            Level1PostgreSql,
            Level1SqlServer,
            Level2PostgreSql,
            Level2SqlServer
        }

        const string PlainTable = "MaintNameCheckPlain";
        const string PlainIndex = "IX_MaintNameCheckPlain_Key";
        // The table of an odd-named index, where the index alone has the odd name.
        const string OddIndexTable = "MaintNameCheckOdd";
        const string DefaultOddName = "MaintNameCheck odd$name";
        const string SkippedWarningText = "can't safely be placed in a maintenance statement";
        const string SkippedCountText = "skipped because their names can't safely be placed in a maintenance statement";

        /// <summary>
        /// What one run did: its maintenance log, the statements it executed, its log lines, and the exceptions it logged.
        /// </summary>
        sealed record RunResult(DbDBMaintenanceLog2 MaintenanceLog, IReadOnlyList<string> Statements, IReadOnlyList<string> LogLines, string LoggedExceptions);

        static bool IsLevel1(MaintenancePath path) => path is MaintenancePath.Level1PostgreSql or MaintenancePath.Level1SqlServer;

        static bool IsPostgreSql(MaintenancePath path) => path is MaintenancePath.Level1PostgreSql or MaintenancePath.Level2PostgreSql;

        /// <summary>
        /// The completion line's start, and the noun its count of skipped objects uses, for the path's level.
        /// </summary>
        static string CompletionLineStart(MaintenancePath path) => IsLevel1(path) ? "INFO|Level 1 database maintenance completed successfully" : "INFO|Level 2 database maintenance completed successfully";

        static string SkippedNoun(MaintenancePath path) => IsLevel1(path) ? "table(s)" : "index(es)";

        /// <summary>
        /// The statement the path executes for the plain-named object, whose row needs maintenance.
        /// </summary>
        static string[] PlainStatements(MaintenancePath path) => path switch
        {
            MaintenancePath.Level1PostgreSql => [$"VACUUM \"public\".\"{PlainTable}\";", $"ANALYZE \"public\".\"{PlainTable}\";"],
            MaintenancePath.Level1SqlServer => [$"UPDATE STATISTICS [dbo].[{PlainTable}];"],
            MaintenancePath.Level2PostgreSql => [$"REINDEX INDEX \"public\".\"{PlainIndex}\";"],
            MaintenancePath.Level2SqlServer => [$"ALTER INDEX [{PlainIndex}] ON [dbo].[{PlainTable}] REBUILD;"],
            _ => throw new ArgumentOutOfRangeException(nameof(path))
        };

        /// <summary>
        /// The exceptions handed to the exception helper, each with the prefix it was logged with.
        /// </summary>
        static string LoggedExceptions(Mock<IExceptionHelper> exceptionHelper)
        {
            var logged = exceptionHelper.Invocations
                .Where(invocation => invocation.Method.Name == nameof(IExceptionHelper.LogException))
                .Select(invocation => $"[{invocation.Arguments[2]}: {(invocation.Arguments[0] as Exception)?.Message}]")
                .ToList();
            return logged.Count == 0 ? "none" : string.Join(" ", logged);
        }

        static Mock<IBaseRepository<T>> ViewRepository<T>(params T[] rows) where T : class
        {
            var repository = new Mock<IBaseRepository<T>>(MockBehavior.Strict);
            // A List: the service casts what the read returns to one, as a real read's result is.
            repository
                .Setup(repo => repo.GetAllAsync(It.IsAny<CancellationTokenSource>(), It.IsAny<int?>(), It.IsAny<DateTime?>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<IDatabaseUnitOfWorkContext>()))
                .Returns(() => Task.FromResult<IEnumerable<T>>(new List<T>(rows)));
            return repository;
        }

        static void SetField(DatabaseMaintenanceService2 service, string fieldName, object value)
        {
            typeof(DatabaseMaintenanceService2).GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(service, value);
        }

        static DbvwStatForLevel1DBMaintenance_PG Level1PostgreSqlRow(string tableName, bool needsMaintenance) => needsMaintenance
            // Over the vacuum thresholds, so the table is vacuumed and analyzed.
            ? new() { SchemaName = "public", TableName = tableName, LiveTuples = 10000, DeadTuples = 5000, PctDeadTuples = 0.5, ModsSinceLastAnalyze = 5000, PctModsSinceLastAnalyze = 0.5 }
            // Under every threshold.
            : new() { SchemaName = "public", TableName = tableName, LiveTuples = 10000, DeadTuples = 10, PctDeadTuples = 0.001, ModsSinceLastAnalyze = 10, PctModsSinceLastAnalyze = 0.001 };

        static DbvwStatForLevel1DBMaintenance_MSSQL Level1SqlServerRow(string tableName, bool needsMaintenance) =>
            new() { SchemaName = "dbo", TableName = tableName, RecordCount = 10000, ModsSinceLastStatsUpdate = needsMaintenance ? 5000 : 500, PctModsSinceLastStatsUpdate = needsMaintenance ? 50 : 5 };

        static DbvwStatForLevel2DBMaintenance_PG Level2PostgreSqlRow(string tableName, string indexName, bool needsMaintenance) =>
            new() { SchemaName = "public", TableName = tableName, IndexName = indexName, IndexSize = 1_000_000, IndexSizeText = "977 kB", IndexBloatRatio = needsMaintenance ? 0.9 : 0.1, IndexBloatRatioMeasured = true };

        static DbvwStatForLevel2DBMaintenance_MSSQL Level2SqlServerRow(string tableName, string indexName, bool needsMaintenance, long partitionNumber = 1, long totalPartitions = 1, double pctHighFragPartitions = -1) =>
            new()
            {
                SchemaName = "dbo",
                TableName = tableName,
                IndexName = indexName,
                PartitionNumber = partitionNumber,
                FragmentationPct = needsMaintenance ? 50 : 5,
                IndexSizeKB = 1000,
                TotalPartitions = totalPartitions,
                HighFragPartitions = needsMaintenance ? totalPartitions : 0,
                // Over the whole-index rebuild threshold when the index needs maintenance, unless given.
                PctHighFragPartitions = pctHighFragPartitions >= 0 ? pctHighFragPartitions : needsMaintenance ? 100 : 0
            };

        /// <summary>
        /// A service on the path's engine, with Level 1 and Level 2 enabled and due, no maintenance window, the real
        /// <see cref="StringHelper"/>, and its view and statement repositories swapped for mocks. Each view returns
        /// <paramref name="level1PostgreSqlRows"/> and the rest, and every statement is added to <paramref name="statements"/>.
        /// </summary>
        static DatabaseMaintenanceService2 CreateService(MaintenancePath path, Mock<IExceptionHelper> exceptionHelper, ConcurrentQueue<string> statements,
            DbvwStatForLevel1DBMaintenance_PG[] level1PostgreSqlRows = null, DbvwStatForLevel1DBMaintenance_MSSQL[] level1SqlServerRows = null,
            DbvwStatForLevel2DBMaintenance_PG[] level2PostgreSqlRows = null, DbvwStatForLevel2DBMaintenance_MSSQL[] level2SqlServerRows = null)
        {
            var configuration = new Mock<IAdapterConfiguration>();
            configuration.Setup(adapterConfiguration => adapterConfiguration.EnableLevel1DatabaseMaintenance).Returns(true);
            configuration.Setup(adapterConfiguration => adapterConfiguration.Level1DatabaseMaintenanceIntervalMinutes).Returns(60);
            configuration.Setup(adapterConfiguration => adapterConfiguration.EnableLevel2DatabaseMaintenance).Returns(true);
            configuration.Setup(adapterConfiguration => adapterConfiguration.Level2DatabaseMaintenanceIntervalMinutes).Returns(1440);
            configuration.Setup(adapterConfiguration => adapterConfiguration.EnableLevel2DatabaseMaintenanceWindow).Returns(false);
            var context = new Mock<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>();
            context.Setup(unitOfWorkContext => unitOfWorkContext.ProviderType).Returns(IsPostgreSql(path) ? DataAccessProviderType.PostgreSQL : DataAccessProviderType.SQLServer);
            context.Setup(unitOfWorkContext => unitOfWorkContext.CreateUnitOfWork(It.IsAny<Databases>())).Returns(() => new UnitOfWork(new FakeDbConnection("adapter", []), 30));
            var service = new DatabaseMaintenanceService2(configuration.Object, Mock.Of<IAdapterEnvironment<DbOServiceTracking2>>(), Mock.Of<IAdapterDatabaseObjectNames>(),
                new NoWaitAwaiter<DatabaseMaintenanceService2>(), Mock.Of<IDateTimeHelper>(), exceptionHelper.Object, Mock.Of<IGenericEntityPersister<DbDBMaintenanceLog2>>(),
                Mock.Of<IServiceTracker<DbOServiceTracking2>>(), new RecordingStateMachine(), new StringHelper(), context.Object, Mock.Of<IGcapWriterStatusReporter>(),
                new Mock<IGcapManifestPurger>(MockBehavior.Strict).Object, new Mock<IGcapMaintenanceRequestStore>(MockBehavior.Strict).Object, Mock.Of<IAdapterStopTokens>())
            {
                WaitTimeoutForPausingOtherServices = TimeSpan.FromSeconds(10),
                PauseCheckInterval = TimeSpan.FromMilliseconds(10)
            };

            SetField(service, "dbvwStatForLevel1DBMaintenance_PGRepo", ViewRepository(level1PostgreSqlRows ?? []).Object);
            SetField(service, "dbvwStatForLevel1DBMaintenance_MSSQLRepo", ViewRepository(level1SqlServerRows ?? []).Object);
            SetField(service, "dbvwStatForLevel2DBMaintenance_PGRepo", ViewRepository(level2PostgreSqlRows ?? []).Object);
            SetField(service, "dbvwStatForLevel2DBMaintenance_MSSQLRepo", ViewRepository(level2SqlServerRows ?? []).Object);

            var statementRepository = new Mock<IBaseRepository<DbDBMaintenanceLog2>>(MockBehavior.Strict);
            statementRepository
                .Setup(repo => repo.ExecuteAsync(It.IsAny<string>(), It.IsAny<object[]>(), It.IsAny<CancellationTokenSource>(), It.IsAny<bool>(), It.IsAny<IDatabaseUnitOfWorkContext>()))
                .Callback((string sql, object[] _, CancellationTokenSource _, bool _, IDatabaseUnitOfWorkContext _) => statements.Enqueue(sql))
                .ReturnsAsync(true);
            SetField(service, "maintenanceStatementRepo", statementRepository.Object);
            return service;
        }

        /// <summary>
        /// Runs the path's maintenance level once, against views that return an odd-named object's row first and a
        /// plain-named one's after; the odd-named object's row needs maintenance if <paramref name="oddNeedsMaintenance"/>.
        /// On Level 1 the odd name is the table's; on Level 2 the index's.
        /// </summary>
        static Task<RunResult> RunWithAnOddNamedObjectAsync(MaintenancePath path, string oddName, bool oddNeedsMaintenance, CancellationToken cancellationToken)
        {
            return path switch
            {
                MaintenancePath.Level1PostgreSql => RunAsync(path, cancellationToken, level1PostgreSqlRows: [Level1PostgreSqlRow(oddName, oddNeedsMaintenance), Level1PostgreSqlRow(PlainTable, true)]),
                MaintenancePath.Level1SqlServer => RunAsync(path, cancellationToken, level1SqlServerRows: [Level1SqlServerRow(oddName, oddNeedsMaintenance), Level1SqlServerRow(PlainTable, true)]),
                MaintenancePath.Level2PostgreSql => RunAsync(path, cancellationToken, level2PostgreSqlRows: [Level2PostgreSqlRow(OddIndexTable, oddName, oddNeedsMaintenance), Level2PostgreSqlRow(PlainTable, PlainIndex, true)]),
                MaintenancePath.Level2SqlServer => RunAsync(path, cancellationToken, level2SqlServerRows: [Level2SqlServerRow(OddIndexTable, oddName, oddNeedsMaintenance), Level2SqlServerRow(PlainTable, PlainIndex, true)]),
                _ => throw new ArgumentOutOfRangeException(nameof(path))
            };
        }

        static async Task<RunResult> RunAsync(MaintenancePath path, CancellationToken cancellationToken,
            DbvwStatForLevel1DBMaintenance_PG[] level1PostgreSqlRows = null, DbvwStatForLevel1DBMaintenance_MSSQL[] level1SqlServerRows = null,
            DbvwStatForLevel2DBMaintenance_PG[] level2PostgreSqlRows = null, DbvwStatForLevel2DBMaintenance_MSSQL[] level2SqlServerRows = null)
        {
            var exceptionHelper = new Mock<IExceptionHelper>();
            var statements = new ConcurrentQueue<string>();
            var service = CreateService(path, exceptionHelper, statements, level1PostgreSqlRows, level1SqlServerRows, level2PostgreSqlRows, level2SqlServerRows);
            using var capture = new LogLineCapture(typeof(DatabaseMaintenanceService2));
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            var maintenanceLog = IsLevel1(path)
                ? await service.ExecuteLevel1DatabaseMaintenanceIfNeededAsync(cancellationTokenSource, cancellationToken)
                : await service.ExecuteLevel2DatabaseMaintenanceIfNeededAsync(cancellationTokenSource, cancellationToken);

            return new RunResult(maintenanceLog, statements.ToArray(), capture.Lines, LoggedExceptions(exceptionHelper));
        }

        /// <summary>
        /// Asserts that the run succeeded; if it didn't, the message shows the exceptions it logged.
        /// </summary>
        static void AssertRunSucceeded(RunResult result)
        {
            Assert.NotNull(result.MaintenanceLog);
            Assert.True(result.MaintenanceLog.Success, $"The run was recorded as failed. Exceptions logged: {result.LoggedExceptions}");
        }

        static IReadOnlyList<string> WarningsNaming(RunResult result, string name) =>
            result.LogLines.Where(line => line.StartsWith("WARN|", StringComparison.Ordinal) && line.Contains(name, StringComparison.Ordinal)).ToList();

        static string CompletionLine(RunResult result, MaintenancePath path)
        {
            var completionLines = result.LogLines.Where(line => line.StartsWith(CompletionLineStart(path), StringComparison.Ordinal)).ToList();
            Assert.True(completionLines.Count == 1, $"Expected one completion line, found {completionLines.Count}. Lines: {string.Join(" / ", result.LogLines)}");
            return completionLines[0];
        }

        /// <summary>
        /// Asserts that the run skipped nothing: no skip warning, and no count of skipped objects in its completion line.
        /// </summary>
        static void AssertNothingSkipped(RunResult result, MaintenancePath path)
        {
            Assert.DoesNotContain(result.LogLines, line => line.StartsWith("WARN|", StringComparison.Ordinal) && line.Contains(SkippedWarningText, StringComparison.Ordinal));
            Assert.DoesNotContain("skipped", CompletionLine(result, path));
        }

        /// <summary>
        /// A SQL Server Level 2 view row for one partition of a plain-named index, with the fragmentation and the share of
        /// highly fragmented partitions given.
        /// </summary>
        static DbvwStatForLevel2DBMaintenance_MSSQL Level2SqlServerPartitionRow(string indexName, double fragmentationPct, long partitionNumber, long totalPartitions, double pctHighFragPartitions) =>
            new()
            {
                SchemaName = "dbo",
                TableName = PlainTable,
                IndexName = indexName,
                PartitionNumber = partitionNumber,
                FragmentationPct = fragmentationPct,
                IndexSizeKB = 1000,
                TotalPartitions = totalPartitions,
                HighFragPartitions = (long)Math.Round(totalPartitions * pctHighFragPartitions / 100),
                PctHighFragPartitions = pctHighFragPartitions
            };

        /// <summary>
        /// Every path, with each kind of character that fails the check: a space, a dollar sign, a dot, a closing bracket and
        /// a double quote, the last two being the ones that end a quoted identifier on SQL Server and PostgreSQL; and an
        /// accented letter, which both engines accept in a name but the check does not.
        /// </summary>
        public static TheoryData<MaintenancePath, string> PathsAndOddNames()
        {
            var data = new TheoryData<MaintenancePath, string>();
            foreach (var path in Enum.GetValues<MaintenancePath>())
            {
                foreach (var oddName in new[] { "MaintNameCheck odd", "MaintNameCheck$odd", "MaintNameCheck.odd", "MaintNameCheck]odd", "MaintNameCheck\"odd", "MaintNameCheckVéhicule" })
                {
                    data.Add(path, oddName);
                }
            }
            return data;
        }

        /// <summary>
        /// An odd-named object that needs maintenance is skipped with one warning naming it, which quotes the name that
        /// failed the check; no statement names it; the plain-named object after it is maintained; the run succeeds, and its
        /// completion line counts one skipped object.
        /// </summary>
        [Theory(Timeout = 30000)]
        [MemberData(nameof(PathsAndOddNames))]
        public async Task OddNamedObjectNeedingMaintenance_IsSkippedWithAWarning_AndTheRestAreMaintained(MaintenancePath path, string oddName)
        {
            var result = await RunWithAnOddNamedObjectAsync(path, oddName, oddNeedsMaintenance: true, TestContext.Current.CancellationToken);

            AssertRunSucceeded(result);
            Assert.Equal(PlainStatements(path), result.Statements);
            Assert.DoesNotContain(result.Statements, statement => statement.Contains(oddName, StringComparison.Ordinal));
            var warning = Assert.Single(WarningsNaming(result, oddName));
            Assert.Contains(SkippedWarningText, warning);
            Assert.Contains($"the name '{oddName}' ", warning);
            Assert.Contains($". 1 {SkippedNoun(path)} {SkippedCountText}", CompletionLine(result, path));
        }

        /// <summary>
        /// An odd-named object that needs no maintenance is passed over as before: no warning, and no count of skipped
        /// objects in the completion line.
        /// </summary>
        [Theory(Timeout = 30000)]
        [InlineData(MaintenancePath.Level1PostgreSql)]
        [InlineData(MaintenancePath.Level1SqlServer)]
        [InlineData(MaintenancePath.Level2PostgreSql)]
        [InlineData(MaintenancePath.Level2SqlServer)]
        public async Task OddNamedObjectNeedingNoMaintenance_IsPassedOverWithoutAWarning(MaintenancePath path)
        {
            var result = await RunWithAnOddNamedObjectAsync(path, DefaultOddName, oddNeedsMaintenance: false, TestContext.Current.CancellationToken);

            AssertRunSucceeded(result);
            Assert.Equal(PlainStatements(path), result.Statements);
            Assert.Empty(WarningsNaming(result, DefaultOddName));
            Assert.DoesNotContain("skipped", CompletionLine(result, path));
        }

        /// <summary>
        /// The PostgreSQL Level 1 view's odd-named table needing only an ANALYZE is skipped as one needing a VACUUM is.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task Level1PostgreSql_OddNamedTableNeedingOnlyAnAnalyze_IsSkippedWithAWarning()
        {
            var analyzeOnly = new DbvwStatForLevel1DBMaintenance_PG { SchemaName = "public", TableName = DefaultOddName, LiveTuples = 10000, DeadTuples = 10, PctDeadTuples = 0.001, ModsSinceLastAnalyze = 5000, PctModsSinceLastAnalyze = 0.5 };

            var result = await RunAsync(MaintenancePath.Level1PostgreSql, TestContext.Current.CancellationToken, level1PostgreSqlRows: [analyzeOnly, Level1PostgreSqlRow(PlainTable, true)]);

            AssertRunSucceeded(result);
            Assert.Equal(PlainStatements(MaintenancePath.Level1PostgreSql), result.Statements);
            Assert.Single(WarningsNaming(result, DefaultOddName));
            Assert.Contains($". 1 table(s) {SkippedCountText}", CompletionLine(result, MaintenancePath.Level1PostgreSql));
        }

        /// <summary>
        /// The SQL Server Level 2 view returns a row for each partition of an index. An odd-named index with two partitions
        /// needing maintenance, whether rebuilt whole or partition by partition, is warned about once and counted once.
        /// </summary>
        [Theory(Timeout = 30000)]
        [InlineData(100)]
        [InlineData(40)]
        public async Task Level2SqlServer_OddNamedIndexWithTwoPartitions_IsWarnedAboutAndCountedOnce(double pctHighFragPartitions)
        {
            var result = await RunAsync(MaintenancePath.Level2SqlServer, TestContext.Current.CancellationToken, level2SqlServerRows:
            [
                Level2SqlServerRow(OddIndexTable, DefaultOddName, true, partitionNumber: 1, totalPartitions: 2, pctHighFragPartitions: pctHighFragPartitions),
                Level2SqlServerRow(OddIndexTable, DefaultOddName, true, partitionNumber: 2, totalPartitions: 2, pctHighFragPartitions: pctHighFragPartitions),
                Level2SqlServerRow(PlainTable, PlainIndex, true)
            ]);

            AssertRunSucceeded(result);
            Assert.Equal(PlainStatements(MaintenancePath.Level2SqlServer), result.Statements);
            Assert.Single(WarningsNaming(result, DefaultOddName));
            Assert.Contains($". 1 index(es) {SkippedCountText}", CompletionLine(result, MaintenancePath.Level2SqlServer));
        }

        /// <summary>
        /// On SQL Server the table's name is checked too: an index with a plain name on an odd-named table is skipped, and
        /// the warning quotes the table's name, the one to rename, and not the index's.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task Level2SqlServer_PlainNamedIndexOnAnOddNamedTable_IsSkippedWithAWarning()
        {
            const string plainIndexOnOddTable = "IX_MaintNameCheckOdd_Key";
            var result = await RunAsync(MaintenancePath.Level2SqlServer, TestContext.Current.CancellationToken, level2SqlServerRows: [Level2SqlServerRow(DefaultOddName, plainIndexOnOddTable, true), Level2SqlServerRow(PlainTable, PlainIndex, true)]);

            AssertRunSucceeded(result);
            Assert.Equal(PlainStatements(MaintenancePath.Level2SqlServer), result.Statements);
            var warning = Assert.Single(WarningsNaming(result, DefaultOddName));
            Assert.Contains($"the name '{DefaultOddName}' ", warning);
            Assert.DoesNotContain($"'{plainIndexOnOddTable}'", warning);
            Assert.Contains($". 1 index(es) {SkippedCountText}", CompletionLine(result, MaintenancePath.Level2SqlServer));
        }

        /// <summary>
        /// On SQL Server, when both the table's name and the index's fail - as with the names SQL Server generates for a
        /// table whose name holds a space - one warning quotes both, and tells the reader to rename each object quoted; an
        /// index named exactly as its table is quoted once.
        /// </summary>
        [Theory(Timeout = 30000)]
        [InlineData("MaintNameCheck odd table", "IX MaintNameCheck odd index")]
        [InlineData("MaintNameCheck odd table", "MaintNameCheck odd table")]
        public async Task Level2SqlServer_OddNamedIndexOnAnOddNamedTable_IsSkippedWithOneWarningQuotingEachName(string oddTable, string oddIndex)
        {
            var result = await RunAsync(MaintenancePath.Level2SqlServer, TestContext.Current.CancellationToken, level2SqlServerRows: [Level2SqlServerRow(oddTable, oddIndex, true), Level2SqlServerRow(PlainTable, PlainIndex, true)]);

            AssertRunSucceeded(result);
            Assert.Equal(PlainStatements(MaintenancePath.Level2SqlServer), result.Statements);
            var warning = Assert.Single(WarningsNaming(result, oddTable));
            var expectedQuotedNames = oddTable == oddIndex ? $"the name '{oddTable}' " : $"the names '{oddTable}', '{oddIndex}' ";
            Assert.Contains(expectedQuotedNames, warning);
            Assert.Contains("Rename each table or index whose name is quoted", warning);
            Assert.Contains($". 1 index(es) {SkippedCountText}", CompletionLine(result, MaintenancePath.Level2SqlServer));
        }

        /// <summary>
        /// A plain-named PostgreSQL table whose dead tuples are under both vacuum thresholds, but whose share of
        /// modifications since its last analyze is over the analyze threshold, is analyzed and not vacuumed.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task Level1PostgreSql_PlainNamedTableNeedingOnlyAnAnalyze_IsAnalyzedOnly()
        {
            var analyzeOnly = new DbvwStatForLevel1DBMaintenance_PG { SchemaName = "public", TableName = PlainTable, LiveTuples = 10000, DeadTuples = 10, PctDeadTuples = 0.001, ModsSinceLastAnalyze = 5000, PctModsSinceLastAnalyze = 0.5 };

            var result = await RunAsync(MaintenancePath.Level1PostgreSql, TestContext.Current.CancellationToken, level1PostgreSqlRows: [analyzeOnly]);

            AssertRunSucceeded(result);
            Assert.Equal([$"ANALYZE \"public\".\"{PlainTable}\";"], result.Statements);
            AssertNothingSkipped(result, MaintenancePath.Level1PostgreSql);
        }

        /// <summary>
        /// A plain-named PostgreSQL table over either vacuum threshold, its dead tuple ratio or its count of dead tuples, is
        /// vacuumed and then analyzed, in that order, though its share of modifications since its last analyze is under the
        /// analyze threshold.
        /// </summary>
        [Theory(Timeout = 30000)]
        [InlineData(100, 0.5)]
        [InlineData(5000, 0.1)]
        public async Task Level1PostgreSql_PlainNamedTableNeedingAVacuum_IsVacuumedThenAnalyzed(long deadTuples, double pctDeadTuples)
        {
            var vacuum = new DbvwStatForLevel1DBMaintenance_PG { SchemaName = "public", TableName = PlainTable, LiveTuples = 50000, DeadTuples = deadTuples, PctDeadTuples = pctDeadTuples, ModsSinceLastAnalyze = 10, PctModsSinceLastAnalyze = 0.001 };

            var result = await RunAsync(MaintenancePath.Level1PostgreSql, TestContext.Current.CancellationToken, level1PostgreSqlRows: [vacuum]);

            AssertRunSucceeded(result);
            Assert.Equal([$"VACUUM \"public\".\"{PlainTable}\";", $"ANALYZE \"public\".\"{PlainTable}\";"], result.Statements);
            AssertNothingSkipped(result, MaintenancePath.Level1PostgreSql);
        }

        /// <summary>
        /// A partition of a plain-named SQL Server index with more than one partition, fragmented over the rebuild threshold,
        /// is rebuilt alone while no more than half of the index's partitions are highly fragmented; at exactly half the
        /// whole index is still not rebuilt.
        /// </summary>
        [Theory(Timeout = 30000)]
        [InlineData(0)]
        [InlineData(50)]
        public async Task Level2SqlServer_PlainNamedIndexPartitionOverTheRebuildThreshold_IsRebuiltAlone(double pctHighFragPartitions)
        {
            var result = await RunAsync(MaintenancePath.Level2SqlServer, TestContext.Current.CancellationToken, level2SqlServerRows: [Level2SqlServerPartitionRow(PlainIndex, 50, partitionNumber: 2, totalPartitions: 2, pctHighFragPartitions)]);

            AssertRunSucceeded(result);
            Assert.Equal([$"ALTER INDEX [{PlainIndex}] ON [dbo].[{PlainTable}] REBUILD PARTITION = 2;"], result.Statements);
            AssertNothingSkipped(result, MaintenancePath.Level2SqlServer);
        }

        /// <summary>
        /// A plain-named SQL Server index fragmented over the reorganize threshold and up to the rebuild threshold is
        /// reorganized: the partition alone when the index has more than one, otherwise the whole index. Fragmentation at
        /// exactly the reorganize threshold needs nothing, and at exactly the rebuild threshold only a reorganize, since both
        /// thresholds must be exceeded.
        /// </summary>
        [Theory(Timeout = 30000)]
        [InlineData(20, 2, " REORGANIZE PARTITION = 2;")]
        [InlineData(20, 1, " REORGANIZE;")]
        [InlineData(30, 2, " REORGANIZE PARTITION = 2;")]
        [InlineData(10, 2, null)]
        public async Task Level2SqlServer_PlainNamedIndexOverTheReorganizeThreshold_UpToTheRebuildThreshold_IsReorganized_AndAtTheReorganizeThresholdNeedsNothing(double fragmentationPct, long totalPartitions, string expectedStatementEnd)
        {
            var result = await RunAsync(MaintenancePath.Level2SqlServer, TestContext.Current.CancellationToken, level2SqlServerRows: [Level2SqlServerPartitionRow(PlainIndex, fragmentationPct, partitionNumber: totalPartitions, totalPartitions, pctHighFragPartitions: 0)]);

            AssertRunSucceeded(result);
            string[] expectedStatements = expectedStatementEnd == null ? [] : [$"ALTER INDEX [{PlainIndex}] ON [dbo].[{PlainTable}]{expectedStatementEnd}"];
            Assert.Equal(expectedStatements, result.Statements);
            AssertNothingSkipped(result, MaintenancePath.Level2SqlServer);
        }

        /// <summary>
        /// A plain-named SQL Server index with more than half of its partitions highly fragmented is rebuilt whole once: the
        /// view's row for its second partition is passed over, since the rebuild included it, and the row of another index
        /// after it is still processed.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task Level2SqlServer_PlainNamedIndexRebuiltWhole_IsRebuiltOnce_AndTheNextIndexIsStillProcessed()
        {
            const string otherIndex = "IX_MaintNameCheckPlain_Other";

            var result = await RunAsync(MaintenancePath.Level2SqlServer, TestContext.Current.CancellationToken, level2SqlServerRows:
            [
                Level2SqlServerPartitionRow(PlainIndex, 50, partitionNumber: 1, totalPartitions: 2, pctHighFragPartitions: 100),
                Level2SqlServerPartitionRow(PlainIndex, 50, partitionNumber: 2, totalPartitions: 2, pctHighFragPartitions: 100),
                Level2SqlServerPartitionRow(otherIndex, 20, partitionNumber: 1, totalPartitions: 2, pctHighFragPartitions: 0)
            ]);

            AssertRunSucceeded(result);
            Assert.Equal([$"ALTER INDEX [{PlainIndex}] ON [dbo].[{PlainTable}] REBUILD;", $"ALTER INDEX [{otherIndex}] ON [dbo].[{PlainTable}] REORGANIZE PARTITION = 1;"], result.Statements);
            AssertNothingSkipped(result, MaintenancePath.Level2SqlServer);
        }

        /// <summary>
        /// A SQL Server Level 2 view row for one partition of an index on the table and in the schema given.
        /// </summary>
        static DbvwStatForLevel2DBMaintenance_MSSQL Level2SqlServerIndexRow(string schemaName, string tableName, string indexName, double fragmentationPct, long partitionNumber, long totalPartitions, double pctHighFragPartitions)
        {
            var row = Level2SqlServerPartitionRow(indexName, fragmentationPct, partitionNumber, totalPartitions, pctHighFragPartitions);
            row.SchemaName = schemaName;
            row.TableName = tableName;
            return row;
        }

        /// <summary>
        /// The statement ending for each kind of maintenance an index after one rebuilt whole may need: rebuilt whole, one
        /// partition rebuilt, or one partition reorganized; with the fragmentation and the share of highly fragmented
        /// partitions that call for it.
        /// </summary>
        public static TheoryData<double, double, string> SecondIndexMaintenance() => new()
        {
            { 50, 100, " REBUILD;" },
            { 50, 0, " REBUILD PARTITION = 1;" },
            { 20, 0, " REORGANIZE PARTITION = 1;" }
        };

        /// <summary>
        /// SQL Server index names are unique within a table, not within a database. An index with the same name as one just
        /// rebuilt whole, but on another table - next in the view's order, which sorts by table and then index - is still
        /// maintained: it isn't one of the partitions the rebuild covered. Each kind of maintenance it may need is tried.
        /// </summary>
        [Theory(Timeout = 30000)]
        [MemberData(nameof(SecondIndexMaintenance))]
        public async Task Level2SqlServer_IndexWithTheNameOfOneRebuiltWholeOnAnotherTable_IsStillMaintained(double fragmentationPct, double pctHighFragPartitions, string expectedStatementEnd)
        {
            const string sharedIndexName = "IX_MaintNameCheck_Shared";
            const string firstTable = "MaintNameCheckFirst";
            const string secondTable = "MaintNameCheckSecond";

            var result = await RunAsync(MaintenancePath.Level2SqlServer, TestContext.Current.CancellationToken, level2SqlServerRows:
            [
                Level2SqlServerIndexRow("dbo", firstTable, sharedIndexName, 50, partitionNumber: 1, totalPartitions: 2, pctHighFragPartitions: 100),
                Level2SqlServerIndexRow("dbo", firstTable, sharedIndexName, 50, partitionNumber: 2, totalPartitions: 2, pctHighFragPartitions: 100),
                Level2SqlServerIndexRow("dbo", secondTable, sharedIndexName, fragmentationPct, partitionNumber: 1, totalPartitions: 2, pctHighFragPartitions)
            ]);

            AssertRunSucceeded(result);
            Assert.Equal([$"ALTER INDEX [{sharedIndexName}] ON [dbo].[{firstTable}] REBUILD;", $"ALTER INDEX [{sharedIndexName}] ON [dbo].[{secondTable}]{expectedStatementEnd}"], result.Statements);
            AssertNothingSkipped(result, MaintenancePath.Level2SqlServer);
        }

        /// <summary>
        /// An index with the same table and index names as one just rebuilt whole, but in another schema, is still
        /// maintained. The view returns only one schema's indexes today, and its order doesn't sort by schema, so the rows of
        /// two such indexes would be interleaved if it returned more.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task Level2SqlServer_IndexWithTheNamesOfOneRebuiltWholeInAnotherSchema_IsStillMaintained()
        {
            const string otherSchema = "MaintNameCheckOther";

            var result = await RunAsync(MaintenancePath.Level2SqlServer, TestContext.Current.CancellationToken, level2SqlServerRows:
            [
                Level2SqlServerIndexRow("dbo", PlainTable, PlainIndex, 50, partitionNumber: 1, totalPartitions: 2, pctHighFragPartitions: 100),
                Level2SqlServerIndexRow(otherSchema, PlainTable, PlainIndex, 50, partitionNumber: 1, totalPartitions: 2, pctHighFragPartitions: 100),
                Level2SqlServerIndexRow("dbo", PlainTable, PlainIndex, 50, partitionNumber: 2, totalPartitions: 2, pctHighFragPartitions: 100),
                Level2SqlServerIndexRow(otherSchema, PlainTable, PlainIndex, 50, partitionNumber: 2, totalPartitions: 2, pctHighFragPartitions: 100)
            ]);

            AssertRunSucceeded(result);
            Assert.Equal([$"ALTER INDEX [{PlainIndex}] ON [dbo].[{PlainTable}] REBUILD;", $"ALTER INDEX [{PlainIndex}] ON [{otherSchema}].[{PlainTable}] REBUILD;"], result.Statements);
            AssertNothingSkipped(result, MaintenancePath.Level2SqlServer);
        }

        /// <summary>
        /// An index rebuilt whole is rebuilt once, however its partitions' rows are ordered: when a row of another index
        /// rebuilt whole comes between two of its rows, its second row is still passed over.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task Level2SqlServer_IndexRebuiltWhole_IsRebuiltOnce_WhenAnotherIndexsRowComesBetweenItsRows()
        {
            const string otherIndex = "IX_MaintNameCheckPlain_Other";

            var result = await RunAsync(MaintenancePath.Level2SqlServer, TestContext.Current.CancellationToken, level2SqlServerRows:
            [
                Level2SqlServerPartitionRow(PlainIndex, 50, partitionNumber: 1, totalPartitions: 2, pctHighFragPartitions: 100),
                Level2SqlServerPartitionRow(otherIndex, 50, partitionNumber: 1, totalPartitions: 2, pctHighFragPartitions: 100),
                Level2SqlServerPartitionRow(PlainIndex, 50, partitionNumber: 2, totalPartitions: 2, pctHighFragPartitions: 100),
                Level2SqlServerPartitionRow(otherIndex, 50, partitionNumber: 2, totalPartitions: 2, pctHighFragPartitions: 100)
            ]);

            AssertRunSucceeded(result);
            Assert.Equal([$"ALTER INDEX [{PlainIndex}] ON [dbo].[{PlainTable}] REBUILD;", $"ALTER INDEX [{otherIndex}] ON [dbo].[{PlainTable}] REBUILD;"], result.Statements);
            AssertNothingSkipped(result, MaintenancePath.Level2SqlServer);
        }

        /// <summary>
        /// On PostgreSQL the table's name is not checked, since the REINDEX statement names no table: a plain-named index on
        /// an odd-named table is reindexed, without a warning.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task Level2PostgreSql_PlainNamedIndexOnAnOddNamedTable_IsReindexed()
        {
            var result = await RunAsync(MaintenancePath.Level2PostgreSql, TestContext.Current.CancellationToken, level2PostgreSqlRows: [Level2PostgreSqlRow(DefaultOddName, PlainIndex, true)]);

            AssertRunSucceeded(result);
            Assert.Equal(PlainStatements(MaintenancePath.Level2PostgreSql), result.Statements);
            Assert.Empty(WarningsNaming(result, DefaultOddName));
            AssertNothingSkipped(result, MaintenancePath.Level2PostgreSql);
        }
    }
}
