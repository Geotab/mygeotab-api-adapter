using Geotab.Checkmate.ObjectModel;
using Microsoft.Extensions.Time.Testing;
using Moq;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.EntityPersisters;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Exceptions;
using MyGeotabAPIAdapter.GeotabObjectMappers;
using MyGeotabAPIAdapter.Logging;
using MyGeotabAPIAdapter.MyGeotabAPI;
using MyGeotabAPIAdapter.Services;
using System;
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
    /// <see cref="DVIRLogProcessor2"/>'s list of defects, which it reads from MyGeotab's defect lists at its first iteration
    /// and then once per refresh interval, and through which it finds each DVIR defect's part and defect list. A refresh
    /// whose call to MyGeotab fails must leave the list as it was, and be tried again at the next iteration, not at the end
    /// of the next refresh interval. A DVIR defect whose defect isn't in the list (one added to a defect list since the last
    /// read, say) must make the service read the defect lists again before its batch is written, at most once a minute, so
    /// that the defect is found; a defect that even that read doesn't find is in no defect list, and its DVIR defect is
    /// written with the defect list, part and severity it was stored with, or without any if it isn't stored yet, instead
    /// of being dropped while its batch is committed.
    /// The tests call the service's private refresh, resolution and mapping methods directly: the rest of an iteration
    /// writes through a real database connection.
    /// </summary>
    public class DVIRLogProcessor2DefectListTests
    {
        const int RefreshIntervalMinutes = 60;

        static readonly Id FirstListDefectId = Id.Create(new Guid("42380000-0000-4000-8000-000000000003"));
        static readonly Id FirstListPartId = Id.Create(new Guid("42380000-0000-4000-8000-000000000002"));
        static readonly Id SecondListDefectId = Id.Create(new Guid("42380000-0000-4000-8000-000000000013"));
        static readonly Id SecondListPartId = Id.Create(new Guid("42380000-0000-4000-8000-000000000012"));

        // A defect added to the first list's part after the service's first read, and two defects in no defect list.
        static readonly Id LaterDefectId = Id.Create(new Guid("42888000-0000-4000-8000-000000000004"));
        static readonly Id UnlistedDefectId = Id.Create(new Guid("42888000-0000-4000-8000-0000000000a1"));
        static readonly Id OtherUnlistedDefectId = Id.Create(new Guid("42888000-0000-4000-8000-0000000000a2"));

        // The failure as the MyGeotab API helper passes it on at once, without retrying: MyGeotab reports its database
        // unavailable, as it can during maintenance. (A call that times out, or can't connect, is retried until MyGeotab answers.)
        static MyGeotabConnectionException ConnectionFailure() => new("An exception occurred while attempting to get data from the Geotab API via CallAsync (Get).", new Exception("DbUnavailableException: The database is unavailable."));

        // A defect list with one part, which has one defect.
        static Defect DefectListOf(string listGuid, Id partId, Id defectId) => new()
        {
            Id = Id.Create(new Guid(listGuid)),
            Name = $"defect list {listGuid}",
            AssetType = DefectAssetType.Device,
            Children =
            [
                new Defect
                {
                    Id = partId,
                    Name = $"part {partId}",
                    Children = [new Defect { Id = defectId, Name = $"defect {defectId}", Severity = DefectSeverity.Critical, Children = [] }],
                },
            ],
        };

        static Defect FirstList() => DefectListOf("42380000-0000-4000-8000-000000000001", FirstListPartId, FirstListDefectId);

        // The first list, with the later defect added to its part.
        static Defect FirstListWithLaterDefect()
        {
            var list = FirstList();
            list.Children[0].Children.Add(new Defect { Id = LaterDefectId, Name = $"defect {LaterDefectId}", Severity = DefectSeverity.Normal, Children = [] });
            return list;
        }

        static int dvirSequence;

        // A DVIR log with a DVIR defect, which has one remark, on each of the defects named.
        static DVIRLog DVIRLogOn(params Id[] defectIds) => new()
        {
            Id = Id.Create(Guid.NewGuid()),
            DateTime = new DateTime(2026, 11, 30, 8, 0, 0, DateTimeKind.Utc),
            DVIRDefects = defectIds.Select(defectId => new DVIRDefect
            {
                Id = Id.Create(Guid.NewGuid()),
                Defect = new Defect { Id = defectId },
                RepairStatus = RepairStatusType.NotRepaired,
                DefectRemarks = [new DefectRemark { Id = Id.Create(Guid.NewGuid()), DateTime = new DateTime(2026, 11, 30, 8, 1, 0, DateTimeKind.Utc), Remark = $"remark {Interlocked.Increment(ref dvirSequence)}" }],
            }).ToList(),
        };

        /// <summary>
        /// A DVIR log comes in with a DVIR defect on a defect added to its list after the service's last read. The service
        /// must read the defect lists again, at once, and map the DVIR defect with the part and defect list it finds, and
        /// its remark.
        /// </summary>
        [Fact]
        public async Task ADefectAddedToItsListAfterTheLastRead_ForcesAReadAtOnce_AndIsWrittenWithItsPartAndList()
        {
            var rig = new Rig();
            rig.Replies.Enqueue(() => [FirstList()]);
            rig.Replies.Enqueue(() => [FirstListWithLaterDefect()]);
            await rig.RefreshAsync();

            var log = DVIRLogOn(LaterDefectId);
            await rig.ResolveAsync(log);

            Assert.Equal(2, rig.Calls);
            Assert.Empty(rig.Delays);
            var (defects, remarks) = rig.Map(log);
            var defect = Assert.Single(defects);
            Assert.Equal((LaterDefectId.ToString(), FirstListPartId.ToString(), FirstList().Id.ToString()), (defect.DefectId, defect.PartId, defect.DefectListId));
            Assert.Equal((short?)DefectSeverity.Normal, defect.DefectSeverityId);
            Assert.Equal(defect.id, Assert.Single(remarks).DVIRDefectId);
        }

        /// <summary>
        /// A batch whose DVIR defects are all on defects in the list, or on a part (a DVIR defect logged as "other"), makes
        /// the service read nothing again.
        /// </summary>
        [Fact]
        public async Task ABatchWhoseDefectsAreAllInTheList_ForcesNoRead()
        {
            var rig = new Rig();
            rig.Replies.Enqueue(() => [FirstList()]);
            await rig.RefreshAsync();

            await rig.ResolveAsync(DVIRLogOn(FirstListDefectId), DVIRLogOn(FirstListPartId), DVIRLogOn());

            Assert.Equal(1, rig.Calls);
            Assert.Empty(rig.Delays);
        }

        /// <summary>
        /// A DVIR defect's defect isn't found even by a read of the defect lists made after its batch was fetched: it is in no
        /// defect list. The DVIR defect must be mapped, with its defect's id and its remark, but no defect list, part or
        /// severity, rather than dropped. The defect is remembered: a later batch naming it again forces no read.
        /// </summary>
        [Fact]
        public async Task ADefectInNoList_IsWrittenWithoutAListAfterOneForcedRead_AndForcesNoFurtherRead()
        {
            var rig = new Rig();
            rig.Replies.Enqueue(() => [FirstList()]);
            rig.Replies.Enqueue(() => [FirstList()]);
            await rig.RefreshAsync();

            var log = DVIRLogOn(UnlistedDefectId, FirstListDefectId);
            await rig.ResolveAsync(log);
            Assert.Equal(2, rig.Calls);

            var (defects, remarks) = rig.Map(log);
            Assert.Equal(2, defects.Count);
            var unlisted = Assert.Single(defects, defect => defect.DefectId == UnlistedDefectId.ToString());
            Assert.Equal(((string)null, (string)null, (string)null, (string)null, (short?)null), (unlisted.DefectListId, unlisted.DefectListName, unlisted.DefectListAssetType, unlisted.PartId, unlisted.DefectSeverityId));
            Assert.Equal(2, remarks.Count);
            Assert.Contains(remarks, remark => remark.DVIRDefectId == unlisted.id);

            rig.Time.Advance(TimeSpan.FromMinutes(5));
            await rig.ResolveAsync(DVIRLogOn(UnlistedDefectId));
            Assert.Equal(2, rig.Calls);
            Assert.Empty(rig.Delays);
        }

        /// <summary>
        /// A DVIR defect whose defect is in no defect list, but which is stored already (its log came back in the feed after
        /// its defect left its list), must be mapped with the defect list, part, defect name and severity it was stored with,
        /// and its new repair status: the merge writes every column it is given, so nulls here would erase what was stored.
        /// </summary>
        [Fact]
        public async Task AStoredDVIRDefectWhoseDefectIsInNoList_KeepsItsStoredListPartAndSeverity()
        {
            var rig = new Rig();
            rig.Replies.Enqueue(() => [FirstList()]);
            rig.Replies.Enqueue(() => [FirstList()]);
            await rig.RefreshAsync();

            var log = DVIRLogOn(UnlistedDefectId);
            log.DVIRDefects[0].RepairStatus = RepairStatusType.Repaired;
            await rig.ResolveAsync(log);
            var stored = new DbDVIRDefect2
            {
                id = new GeotabIdConverter(Mock.Of<IExceptionHelper>()).ToGuid(log.DVIRDefects[0].Id),
                DefectListAssetType = "Device",
                DefectListId = "stored list",
                DefectListName = "stored list name",
                PartId = "stored part",
                PartName = "stored part name",
                DefectId = UnlistedDefectId.ToString(),
                DefectName = "stored defect name",
                DefectSeverityId = (short)DefectSeverity.Critical,
                RepairStatusId = (short)RepairStatusType.NotRepaired,
            };

            var (defects, remarks) = rig.Map(log, stored);

            var defect = Assert.Single(defects);
            Assert.Equal(("Device", "stored list", "stored list name", "stored part", "stored part name", UnlistedDefectId.ToString(), "stored defect name", (short?)(short)DefectSeverity.Critical),
                (defect.DefectListAssetType, defect.DefectListId, defect.DefectListName, defect.PartId, defect.PartName, defect.DefectId, defect.DefectName, defect.DefectSeverityId));
            Assert.Equal((short?)(short)RepairStatusType.Repaired, defect.RepairStatusId);
            Assert.Equal(defect.id, Assert.Single(remarks).DVIRDefectId);
        }

        /// <summary>
        /// A DVIR defect whose defect is in no defect list has a stored row with nothing to keep: one written earlier without
        /// a defect list, or one stored for another defect. It must be mapped without a defect list, part or severity; the
        /// stored defect name is kept only if the row is for the same defect and MyGeotab sent none.
        /// </summary>
        [Fact]
        public async Task AStoredRowWithoutAListOrForAnotherDefect_IsNotKept()
        {
            var rig = new Rig();
            rig.Replies.Enqueue(() => [FirstList()]);
            rig.Replies.Enqueue(() => [FirstList()]);
            await rig.RefreshAsync();

            var log = DVIRLogOn(UnlistedDefectId, OtherUnlistedDefectId);
            await rig.ResolveAsync(log);
            var idConverter = new GeotabIdConverter(Mock.Of<IExceptionHelper>());
            var storedWithoutAList = new DbDVIRDefect2 { id = idConverter.ToGuid(log.DVIRDefects[0].Id), DefectId = UnlistedDefectId.ToString(), DefectName = "stored defect name" };
            var storedForAnotherDefect = new DbDVIRDefect2 { id = idConverter.ToGuid(log.DVIRDefects[1].Id), DefectId = FirstListDefectId.ToString(), DefectListId = "stored list", PartId = "stored part", DefectName = "another defect", DefectSeverityId = (short)DefectSeverity.Critical };

            var (defects, _) = rig.Map(log, storedWithoutAList, storedForAnotherDefect);

            Assert.Equal(2, defects.Count);
            var first = Assert.Single(defects, defect => defect.DefectId == UnlistedDefectId.ToString());
            Assert.Equal(((string)null, (string)null, (short?)null, "stored defect name"), (first.DefectListId, first.PartId, first.DefectSeverityId, first.DefectName));
            var second = Assert.Single(defects, defect => defect.DefectId == OtherUnlistedDefectId.ToString());
            Assert.Equal(((string)null, (string)null, (short?)null, (string)null), (second.DefectListId, second.PartId, second.DefectSeverityId, second.DefectName));
        }

        /// <summary>
        /// Two batches, 20 seconds apart, each name a different defect in no defect list. The second forced read must wait for
        /// the rest of the minute since the first; a third, more than a minute later, waits for nothing.
        /// </summary>
        [Fact]
        public async Task ForcedReads_AreAtMostOneAMinute()
        {
            var rig = new Rig();
            for (var reply = 0; reply < 4; reply++)
            {
                rig.Replies.Enqueue(() => [FirstList()]);
            }
            await rig.RefreshAsync();

            await rig.ResolveAsync(DVIRLogOn(UnlistedDefectId));
            rig.Time.Advance(TimeSpan.FromSeconds(20));
            await rig.ResolveAsync(DVIRLogOn(OtherUnlistedDefectId));

            Assert.Equal(3, rig.Calls);
            Assert.Equal(new[] { TimeSpan.FromSeconds(40) }, rig.Delays);

            rig.Time.Advance(TimeSpan.FromSeconds(61));
            await rig.ResolveAsync(DVIRLogOn(Id.Create(Guid.NewGuid())));
            Assert.Equal(4, rig.Calls);
            Assert.Single(rig.Delays);
        }

        /// <summary>
        /// The scheduled refresh forgets the defects that earlier reads didn't find: a batch naming one afterwards forces a
        /// read again, in case MyGeotab returns it now.
        /// </summary>
        [Fact]
        public async Task TheScheduledRefresh_ForgetsTheDefectsNotFound()
        {
            var rig = new Rig();
            for (var reply = 0; reply < 4; reply++)
            {
                rig.Replies.Enqueue(() => [FirstList()]);
            }
            await rig.RefreshAsync();
            await rig.ResolveAsync(DVIRLogOn(UnlistedDefectId));
            Assert.Equal(2, rig.Calls);

            rig.EndTheRefreshInterval();
            await rig.RefreshAsync();
            rig.Time.Advance(TimeSpan.FromMinutes(2));
            await rig.ResolveAsync(DVIRLogOn(UnlistedDefectId));

            Assert.Equal(4, rig.Calls);
        }

        /// <summary>
        /// A forced read fails because MyGeotab can't be reached. The failure must reach the caller, so the iteration ends
        /// before its batch is written; the list must stay as it was, and the missing defect must not be remembered, so
        /// that the batch, fetched again, forces another read (after the rest of the minute) and finds the defect.
        /// </summary>
        [Fact]
        public async Task AFailedForcedRead_KeepsTheList_RemembersNothing_AndIsTriedAgain()
        {
            var rig = new Rig();
            rig.Replies.Enqueue(() => [FirstList()]);
            rig.Replies.Enqueue(() => throw ConnectionFailure());
            rig.Replies.Enqueue(() => [FirstListWithLaterDefect()]);
            await rig.RefreshAsync();

            var log = DVIRLogOn(LaterDefectId);
            await Assert.ThrowsAsync<MyGeotabConnectionException>(() => rig.ResolveAsync(log));
            Assert.Equal(2, rig.Defects.Count);

            await rig.ResolveAsync(log);

            Assert.Equal(3, rig.Calls);
            Assert.Equal(new[] { TimeSpan.FromMinutes(1) }, rig.Delays);
            Assert.Equal(FirstListPartId.ToString(), Assert.Single(rig.Map(log).Defects).PartId);
        }

        static Defect SecondList() => DefectListOf("42380000-0000-4000-8000-000000000011", SecondListPartId, SecondListDefectId);

        /// <summary>
        /// The service's first refresh fails: MyGeotab can't be reached. The next iteration must try again, and find the
        /// defect, so that the DVIR defects in that iteration's batch are written with their parts.
        /// </summary>
        [Fact]
        public async Task AFailedFirstRefresh_IsTriedAgainAtTheNextIteration()
        {
            var rig = new Rig();
            rig.Replies.Enqueue(() => throw ConnectionFailure());
            rig.Replies.Enqueue(() => [FirstList()]);

            await Assert.ThrowsAsync<MyGeotabConnectionException>(rig.RefreshAsync);
            Assert.Empty(rig.Defects);

            await rig.RefreshAsync();

            Assert.Equal(2, rig.Calls);
            Assert.Equal(FirstListPartId.ToString(), rig.Defects[FirstListDefectId].PartID);
        }

        /// <summary>
        /// A refresh at the end of the interval fails. The list read before it must stay as it was meanwhile, and the next
        /// iteration must try again and replace it with what MyGeotab returns then.
        /// </summary>
        [Fact]
        public async Task AFailedPeriodicRefresh_KeepsThePreviousList_AndIsTriedAgainAtTheNextIteration()
        {
            var rig = new Rig();
            rig.Replies.Enqueue(() => [FirstList()]);
            rig.Replies.Enqueue(() => throw ConnectionFailure());
            rig.Replies.Enqueue(() => [SecondList()]);

            await rig.RefreshAsync();
            rig.EndTheRefreshInterval();
            await Assert.ThrowsAsync<MyGeotabConnectionException>(rig.RefreshAsync);

            Assert.True(rig.Defects.ContainsKey(FirstListDefectId), "The failed refresh didn't leave the previous list as it was.");
            Assert.Equal(2, rig.Defects.Count);

            await rig.RefreshAsync();

            Assert.Equal(3, rig.Calls);
            Assert.Equal(new[] { SecondListPartId.ToString(), SecondListDefectId.ToString() }.Order(), rig.Defects.Keys.Select(id => id.ToString()).Order());
        }

        /// <summary>
        /// After a successful refresh, the service doesn't read the defect lists again until the interval ends.
        /// </summary>
        [Fact]
        public async Task ASuccessfulRefresh_IsNotRepeatedBeforeTheIntervalEnds()
        {
            var rig = new Rig();
            rig.Replies.Enqueue(() => [FirstList()]);

            await rig.RefreshAsync();
            await rig.RefreshAsync();

            Assert.Equal(1, rig.Calls);
            Assert.True(rig.Defects.ContainsKey(FirstListDefectId));
        }

        /// <summary>
        /// A successful refresh replaces the list: a defect no longer in MyGeotab's defect lists is no longer found. Each
        /// part is in the list too, as the defect a DVIR defect logged as "other" against that part refers to.
        /// </summary>
        [Fact]
        public async Task ASuccessfulRefresh_ReplacesTheList()
        {
            var rig = new Rig();
            rig.Replies.Enqueue(() => [FirstList()]);
            rig.Replies.Enqueue(() => [SecondList()]);

            await rig.RefreshAsync();
            Assert.Equal(new[] { FirstListPartId.ToString(), FirstListDefectId.ToString() }.Order(), rig.Defects.Keys.Select(id => id.ToString()).Order());

            rig.EndTheRefreshInterval();
            await rig.RefreshAsync();

            Assert.Equal(2, rig.Calls);
            Assert.Equal(new[] { SecondListPartId.ToString(), SecondListDefectId.ToString() }.Order(), rig.Defects.Keys.Select(id => id.ToString()).Order());
        }

        /// <summary>
        /// The service, with a MyGeotab API helper whose each call for defect lists takes the next of <see cref="Replies"/>.
        /// </summary>
        sealed class Rig
        {
            readonly DVIRLogProcessor2 processor;

            public Rig()
            {
                var configuration = new Mock<IAdapterConfiguration>();
                configuration.SetupGet(adapterConfiguration => adapterConfiguration.DVIRDefectListCacheRefreshIntervalMinutes).Returns(RefreshIntervalMinutes);
                configuration.SetupGet(adapterConfiguration => adapterConfiguration.TimeoutSecondsForMyGeotabTasks).Returns(30);

                var helper = new Mock<IMyGeotabAPIHelper>();
                helper
                    .Setup(apiHelper => apiHelper.GetAsync<Defect>(It.IsAny<Search>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                    .Returns(() =>
                    {
                        Calls++;
                        return Task.FromResult<IList<Defect>>(Replies.Dequeue()());
                    });

                var idConverter = new GeotabIdConverter(Mock.Of<IExceptionHelper>());
                processor = new DVIRLogProcessor2(configuration.Object, Mock.Of<IAdapterEnvironment<DbOServiceTracking2>>(), new DelayRecordingAwaiter(this),
                    Mock.Of<IExceptionHelper>(), Mock.Of<IGenericEntityPersister<DbStgDVIRLog2>>(), Mock.Of<IGenericEntityPersister<DbStgDVIRDefect2>>(),
                    Mock.Of<IGenericEntityPersister<DbStgDVIRDefectRemark2>>(), new FixedBatchFeeder<DVIRLog>(), new FixedDeviceFilterer(true), idConverter,
                    Mock.Of<IGeotabDVIRLogDbStgDVIRLog2ObjectMapper>(), new GeotabDVIRDefectDbStgDVIRDefect2ObjectMapper(idConverter), new GeotabDVIRDefectRemarkDbStgDVIRDefectRemark2ObjectMapper(idConverter),
                    helper.Object, Mock.Of<IServiceTracker<DbOServiceTracking2>>(), new RecordingStateMachine(), ApiServiceStopTests.CreateAdapterContext(DataAccessProviderType.PostgreSQL).Object,
                    new Mock<IGcapBatchManifestRecorder>(MockBehavior.Strict).Object, Mock.Of<IGcapWriterStatusReporter>(), new SwappableAdapterStopTokens(), Time);
            }

            /// <summary>
            /// The service's clock, which throttles its forced reads of the defect lists. A delay the service waits for
            /// advances it.
            /// </summary>
            public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero));

            /// <summary>
            /// The delays the service waited for, in order.
            /// </summary>
            public List<TimeSpan> Delays { get; } = [];

            /// <summary>
            /// The number of calls for defect lists so far.
            /// </summary>
            public int Calls { get; private set; }

            /// <summary>
            /// What each call for defect lists returns, in order: a reply may throw instead.
            /// </summary>
            public Queue<Func<List<Defect>>> Replies { get; } = new();

            /// <summary>
            /// The service's list of defects now, by defect id.
            /// </summary>
            public IDictionary<Id, DefectListPartDefect2> Defects => (IDictionary<Id, DefectListPartDefect2>)Field("defectListPartDefect2sDictionary").GetValue(processor);

            /// <summary>
            /// Moves the end of the refresh interval to the past, as if the interval had passed.
            /// </summary>
            public void EndTheRefreshInterval() => Field("defectListPartDefect2CacheExpiryTime").SetValue(processor, DateTime.MinValue);

            /// <summary>
            /// Runs the refresh as an iteration of the service's loop does.
            /// </summary>
            public async Task RefreshAsync()
            {
                using var cancellationTokenSource = new CancellationTokenSource();
                await (Task)typeof(DVIRLogProcessor2)
                    .GetMethod("UpdateDefectListPartDefect2sDictionaryAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(processor, [cancellationTokenSource, TestContext.Current.CancellationToken])!;
            }

            /// <summary>
            /// Runs the check that an iteration runs on a batch just fetched, before mapping its DVIR defects: the service
            /// reads the defect lists again if a defect the batch names is missing from them.
            /// </summary>
            public async Task ResolveAsync(params DVIRLog[] batch)
            {
                using var cancellationTokenSource = new CancellationTokenSource();
                await (Task)Method("ResolveDefectsMissingFromDefectListsAsync").Invoke(processor, [batch, cancellationTokenSource, TestContext.Current.CancellationToken])!;
            }

            /// <summary>
            /// Maps the DVIR defects of <paramref name="dvirLog"/>, and their remarks, as an iteration does after
            /// <see cref="ResolveAsync"/>, with <paramref name="storedDVIRDefects"/> as the stored rows the iteration read for
            /// the DVIR defects whose defect is in no defect list (none if not given).
            /// </summary>
            public (List<DbStgDVIRDefect2> Defects, List<DbStgDVIRDefectRemark2> Remarks) Map(DVIRLog dvirLog, params DbDVIRDefect2[] storedDVIRDefects)
            {
                var dbStgDVIRLog2 = new DbStgDVIRLog2 { id = Guid.NewGuid(), GeotabId = dvirLog.Id.ToString(), DateTime = dvirLog.DateTime.Value };
                var defects = new List<DbStgDVIRDefect2>();
                var remarks = new List<DbStgDVIRDefectRemark2>();
                IReadOnlyDictionary<Guid, DbDVIRDefect2> stored = storedDVIRDefects.ToDictionary(storedDVIRDefect => storedDVIRDefect.id);
                Method("MapDVIRDefects").Invoke(processor, [dvirLog, dbStgDVIRLog2, stored, defects, remarks]);
                return (defects, remarks);
            }

            static FieldInfo Field(string name) => typeof(DVIRLogProcessor2).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException($"{nameof(DVIRLogProcessor2)} has no field '{name}'.");

            static MethodInfo Method(string name) => typeof(DVIRLogProcessor2).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException($"{nameof(DVIRLogProcessor2)} has no method '{name}'.");

            /// <summary>
            /// An awaiter that never waits: a delay is recorded in <see cref="Delays"/> and advances <see cref="Time"/> instead.
            /// </summary>
            sealed class DelayRecordingAwaiter(Rig rig) : IBackgroundServiceAwaiter<DVIRLogProcessor2>
            {
                public bool ServiceIsPausedForDatabaseMaintenance => false;
                public string ServiceName => nameof(DVIRLogProcessor2);
                public Task WaitForConfiguredIntervalAsync(TimeSpan delayTimeSpan, DelayIntervalType intervalType, CancellationToken cancellationToken, Func<bool> endEarlyCondition = null, TimeSpan minimumDelayBeforeEndingEarly = default) => Task.CompletedTask;
                public Task<bool> WaitForConnectivityRestorationIfNeededAsync(CancellationToken cancellationToken) => Task.FromResult(false);
                public Task WaitForDelayAsync(TimeSpan delay, string waitDescription, CancellationToken cancellationToken)
                {
                    rig.Delays.Add(delay);
                    rig.Time.Advance(delay);
                    return Task.CompletedTask;
                }
                public Task WaitAsPausedDuringDatabaseMaintenanceAsync(Func<Task> startWait, string waitDescription, CancellationToken cancellationToken) => startWait();
                public async Task<bool> WaitForMyGeotabCallAsync(Func<Task> call, CancellationToken cancellationToken, bool holdAfterFailure = false) { await call(); return false; }
                public Task<TResult> WaitForMyGeotabCallAsync<TResult>(Func<Task<TResult>> call, CancellationToken cancellationToken, bool holdAfterFailure = false) => call();
                public Task WaitForDatabaseMaintenanceCompletionIfNeededAsync(CancellationToken cancellationToken) => Task.CompletedTask;
                public Task WaitForPrerequisiteServicesIfNeededAsync(List<AdapterService> prerequisiteServices, CancellationToken cancellationToken) => Task.CompletedTask;
                public Task WaitForPrerequisiteServiceToProcessEntitiesAsync(AdapterService prerequisiteService, CancellationToken cancellationToken) => Task.CompletedTask;
            }
        }
    }
}
