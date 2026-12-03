using Moq;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.Caches;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.MyGeotabAPI;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Tests that <see cref="AdapterGenericDbObjectCache{T}"/> and <see cref="GenericGeotabGUIDCacheableDbObjectCache2{T1, T2}"/>
    /// reload every row changed since their default date on each refresh: every row except any stamped with exactly
    /// that date, as the sentinel rows are until a merge marks them deleted and re-stamps them. The tables here
    /// answer a changedSince query the way a database does, as GetAllAsync now does. The caches used to pass their
    /// last update time as changedSince. An unchanged table returns nothing for that, and an empty result doesn't
    /// advance a cache's last update time, so every lookup after the update interval would have queried the
    /// database; and a row that appeared after a cache's last update with an earlier stamp would never have been
    /// loaded. Neither happened only because GetAllAsync reused the SQL of each cache's first call, its initial
    /// load, which passes the default date.
    /// </summary>
    public class DbObjectCacheRefreshTests
    {
        const int RowCount = 100;
        static readonly DateTime SeededRecordLastChangedUtc = new(2026, 10, 1, 8, 0, 0, DateTimeKind.Utc);

        /// <summary>
        /// A table whose <see cref="IBaseRepository{T}.GetAllAsync"/> answers the way a database does, and which records
        /// the changedSince of each query.
        /// </summary>
        sealed class FakeTable<T> where T : class, IIdCacheableDbEntity
        {
            public List<T> Rows { get; } = new();
            public List<DateTime?> QueriedChangedSince { get; } = new();

            public IBaseRepository<T> CreateRepository()
            {
                var repository = new Mock<IBaseRepository<T>>();
                repository
                    .Setup(repo => repo.GetAllAsync(It.IsAny<CancellationTokenSource>(), It.IsAny<int?>(), It.IsAny<DateTime?>(), It.IsAny<string>(),
                        It.IsAny<bool>(), It.IsAny<IDatabaseUnitOfWorkContext>()))
                    .Returns((CancellationTokenSource cancellationTokenSource, int? resultsLimit, DateTime? changedSince, string sortColumnName,
                        bool useStandaloneDbConnection, IDatabaseUnitOfWorkContext uowContext) =>
                    {
                        QueriedChangedSince.Add(changedSince);
                        return Task.FromResult<IEnumerable<T>>(Rows.Where(row => changedSince == null || row.LastUpsertedUtc > changedSince).ToList());
                    });
                return repository.Object;
            }
        }

        static DbDevice2 BuildDevice(long id, int entityStatus = 1, DateTime? recordLastChangedUtc = null) => new()
        {
            id = id,
            GeotabId = $"b{id}",
            EntityStatus = entityStatus,
            RecordLastChangedUtc = recordLastChangedUtc ?? SeededRecordLastChangedUtc
        };

        static DbDiagnosticId2 BuildDiagnosticId(long id, DateTime? recordLastChangedUtc = null) => new()
        {
            id = id,
            GeotabGUIDString = $"guid-{id}",
            GeotabId = $"a{id}",
            RecordLastChangedUtc = recordLastChangedUtc ?? SeededRecordLastChangedUtc
        };

        static AdapterGenericDbObjectCache<DbDevice2> CreateDeviceCache(FakeTable<DbDevice2> table, CacheUpdateIntervalClock clock) =>
            new(clock.CreateDateTimeHelper(), Mock.Of<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>(), table.CreateRepository());

        static GenericGeotabGUIDCacheableDbObjectCache2<DbDiagnosticId2, IDatabaseUnitOfWorkContext> CreateDiagnosticIdCache(FakeTable<DbDiagnosticId2> table,
            CacheUpdateIntervalClock clock) =>
            new(clock.CreateDateTimeHelper(), Mock.Of<IGeotabIdConverter>(), Mock.Of<IDatabaseUnitOfWorkContext>(), table.CreateRepository());

        /// <summary>
        /// After the update interval, all the lookups between them make one query, which reads every row changed since the
        /// default date.
        /// </summary>
        [Fact]
        public async Task AdapterGenericDbObjectCache_LookupsAfterTheInterval_MakeOneFullReload()
        {
            var table = new FakeTable<DbDevice2>();
            table.Rows.AddRange(Enumerable.Range(1, RowCount).Select(id => BuildDevice(id)));
            var clock = new CacheUpdateIntervalClock();
            var cache = CreateDeviceCache(table, clock);
            await cache.InitializeAsync(Databases.AdapterDatabase);

            await clock.PassTheIntervalAsync(cache.LastUpdated);
            foreach (var device in table.Rows)
            {
                Assert.Equal(device.id, await cache.GetObjectIdAsync(device.GeotabId));
            }

            // The initial load, then one reload for all the lookups after the interval, each for every row changed since
            // the default date.
            Assert.Equal(new DateTime?[] { cache.DefaultDateTime, cache.DefaultDateTime }, table.QueriedChangedSince);
        }

        /// <summary>
        /// A row stamped with exactly the default date, as a sentinel row is until a merge marks it deleted and
        /// re-stamps it, stays out of the cache on every refresh, while every other row is loaded.
        /// </summary>
        [Fact]
        public async Task AdapterGenericDbObjectCache_ARowStampedWithTheDefaultDate_StaysOutOfTheCache()
        {
            var table = new FakeTable<DbDevice2>();
            var cache = CreateDeviceCache(table, new CacheUpdateIntervalClock());
            table.Rows.AddRange(new[] { new DbDevice2 { id = -1, GeotabId = "NoDeviceId", EntityStatus = 1, RecordLastChangedUtc = cache.DefaultDateTime },
                BuildDevice(1), BuildDevice(2) });
            await cache.InitializeAsync(Databases.AdapterDatabase);
            await cache.UpdateAsync(true);

            Assert.Null(await cache.GetObjectAsync(-1));
            Assert.Null(await cache.GetObjectIdAsync("NoDeviceId"));
            Assert.Equal(2, cache.Count);
            Assert.Equal(new DateTime?[] { cache.DefaultDateTime, cache.DefaultDateTime }, table.QueriedChangedSince);
        }

        /// <summary>
        /// After a merge marks a device deleted, a forced refresh, which each reference processor requests after a
        /// merge, loads the change, even when the database stamped it with a clock behind the adapter's.
        /// </summary>
        [Fact]
        public async Task AdapterGenericDbObjectCache_AForcedRefreshAfterARowIsMarkedDeleted_LoadsTheChange()
        {
            var table = new FakeTable<DbDevice2>();
            table.Rows.AddRange(new[] { BuildDevice(1), BuildDevice(2), BuildDevice(3) });
            var cache = CreateDeviceCache(table, new CacheUpdateIntervalClock());
            await cache.InitializeAsync(Databases.AdapterDatabase);

            // As a merge marks a device that is missing from MyGeotab: a new version of the row, stamped by a database
            // clock a second behind the adapter's.
            table.Rows[1] = BuildDevice(2, entityStatus: 0, recordLastChangedUtc: cache.LastUpdated.AddSeconds(-1));
            await cache.UpdateAsync(true);

            Assert.Equal(0, (await cache.GetObjectAsync(2)).EntityStatus);
            Assert.Equal(3, cache.Count);
            Assert.Equal(new DateTime?[] { cache.DefaultDateTime, cache.DefaultDateTime }, table.QueriedChangedSince);
        }

        /// <summary>
        /// After the update interval, all the lookups between them make one query, which reads every row changed since the
        /// default date.
        /// </summary>
        [Fact]
        public async Task GenericGeotabGUIDCacheableDbObjectCache2_LookupsAfterTheInterval_MakeOneFullReload()
        {
            var table = new FakeTable<DbDiagnosticId2>();
            table.Rows.AddRange(Enumerable.Range(1, RowCount).Select(id => BuildDiagnosticId(id)));
            var clock = new CacheUpdateIntervalClock();
            var cache = CreateDiagnosticIdCache(table, clock);
            await cache.InitializeAsync(Databases.AdapterDatabase);

            await clock.PassTheIntervalAsync(cache.LastUpdated);
            foreach (var diagnosticId in table.Rows)
            {
                Assert.Equal(diagnosticId.id, await cache.GetObjectIdByGeotabGUIDStringAsync(diagnosticId.GeotabGUIDString));
            }

            // The initial load, then one reload for all the lookups after the interval, each for every row changed since
            // the default date.
            Assert.Equal(new DateTime?[] { cache.DefaultDateTime, cache.DefaultDateTime }, table.QueriedChangedSince);
        }

        /// <summary>
        /// A diagnostic id added during the update interval is found after it, even one stamped before the cache's
        /// last update, as a late commit or a database clock behind the adapter's can leave it.
        /// </summary>
        [Fact]
        public async Task GenericGeotabGUIDCacheableDbObjectCache2_ARowAddedDuringTheInterval_IsFoundAfterIt()
        {
            var table = new FakeTable<DbDiagnosticId2>();
            table.Rows.AddRange(new[] { BuildDiagnosticId(1), BuildDiagnosticId(2) });
            var clock = new CacheUpdateIntervalClock();
            var cache = CreateDiagnosticIdCache(table, clock);
            await cache.InitializeAsync(Databases.AdapterDatabase);

            table.Rows.Add(BuildDiagnosticId(3, cache.LastUpdated.AddSeconds(-1)));
            await clock.PassTheIntervalAsync(cache.LastUpdated);

            Assert.Equal(3, await cache.GetObjectIdByGeotabGUIDStringAsync("guid-3"));
            Assert.Equal(new DateTime?[] { cache.DefaultDateTime, cache.DefaultDateTime }, table.QueriedChangedSince);
        }
    }
}
