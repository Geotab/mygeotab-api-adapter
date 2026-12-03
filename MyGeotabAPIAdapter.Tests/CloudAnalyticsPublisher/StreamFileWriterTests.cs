using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using MyGeotabAPIAdapter.Database;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;
using static MyGeotabAPIAdapter.Tests.ReadPlanScenario;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// A stream's files from its groups, against rows in memory and writers that record what they're given: whole groups
    /// chosen before a file opens, by the size estimate and the read bounds' cap; a file of one group cut into parts
    /// between rows, each part's bounds naming its rows; a file of several groups never cut; shortfalls, and groups without
    /// rows making no file; a part rebuilt from its bounds reading the same rows when its statements split differently;
    /// and each file teaching the size estimate its table's bytes per row. The bounds' JSON round-trips exactly and refuses
    /// what this release didn't write.
    /// </summary>
    public sealed class StreamFileWriterTests
    {
        const long Generation = 20261022120000;
        const string Token = "fedcba987654";
        static readonly TableDeclaration Table = TableDeclarations.LogRecords2;
        static readonly GcapStream Stream = GcapStreamCatalog.GetByTableName("LogRecords2");

        static CancellationToken Cancellation => TestContext.Current.CancellationToken;

        static StreamFileSettings Settings(long targetBytes) => new("5.3.0.0", "5.3.0.0", DataAccessProviderType.PostgreSQL, "fleet_db", Generation, Token, Path.Combine(Path.GetTempPath(), "gcap-stream-files"), targetBytes);

        static RowSizeEstimates Estimates(long bytesPerRow)
        {
            var estimates = new RowSizeEstimates();
            estimates.Record("LogRecords2", bytesPerRow * 10, 10);
            return estimates;
        }

        /// <summary>
        /// One window batch an hour, each a group: its recorded rows, and how many of them the table still holds.
        /// </summary>
        static (InMemoryAdapterTables Tables, List<EntryGroup> Groups) Batches(params (int Recorded, int Present)[] batches)
        {
            var tables = new InMemoryAdapterTables();
            var groups = new List<EntryGroup>();
            long id = 1;
            for (var batch = 0; batch < batches.Length; batch++)
            {
                var stamp = Stamp.AddSeconds(batch);
                var from = At(batch, 0);
                for (var row = 0; row < batches[batch].Present; row++)
                {
                    tables.Add("LogRecords2", LogRecord(id++, 1, from.AddSeconds(row), stamp));
                }
                groups.Add(new EntryGroup([Entry(101 + batch, batches[batch].Recorded, stamp, from, from.AddSeconds(Math.Max(0, batches[batch].Recorded - 1)), GcapLocator.Window)]));
            }
            return (tables, groups);
        }

        static (InMemoryAdapterTables Tables, EntryGroup Group, List<long> ReadOrder) ScenarioAsOneGroup()
        {
            var (rows, entries, _) = ReadPlanScenario.Build(device => device, 1000);
            var tables = new InMemoryAdapterTables();
            foreach (var row in rows)
            {
                tables.Add("LogRecords2", row);
            }
            var readOrder = ReadPlanner.PlanInsertOnlyFeed(Table, Stream, entries).Statements.SelectMany(tables.Read).Select(row => (long)row["id"]).ToList();
            return (tables, new EntryGroup(entries), readOrder);
        }

        [Fact]
        public async Task Files_TakeWholeGroupsChosenBeforeTheyOpen_EveryRowCarryingItsGroupsPosition()
        {
            var (tables, groups) = Batches((10, 10), (10, 10), (10, 10), (10, 10), (10, 10));
            var writers = new RecordingWriterFactory(100);
            var result = await new StreamFileWriter(new FakeAdapterRowReader(tables), writers, Estimates(100)).WriteAsync(Settings(2_500), Table, Stream, groups, Cancellation);

            Assert.Equal([(101L, 102L), (103L, 104L), (105L, 105L)], result.Files.Select(file => (file.FirstEntryId, file.LastEntryId)));
            Assert.All(result.Files, file => Assert.Equal(1, file.Part));
            Assert.All(result.Files, file => Assert.Null(file.Bounds.Part));
            Assert.Equal(
                result.Files.Select(file => OutputNames.StreamFile("LogRecords2", Generation, Token, file.FirstEntryId, file.LastEntryId, 1)),
                result.Files.Select(file => file.FileName));
            Assert.Equal(result.Files.Select(file => Path.Combine(Settings(0).LocalDirectory, file.FileName)), writers.Created.Select(writer => writer.Path));
            Assert.Equal([101L, 102L], result.Files[0].Bounds.Groups.Select(group => group.Position));
            Assert.Equal(Enumerable.Repeat(101L, 10).Concat(Enumerable.Repeat(102L, 10)), writers.Created[0].Rows.Select(row => row.Position));
            Assert.Equal((101L, 102L, OutputKind.Stream, (int?)null), (writers.Created[0].Identity.PositionFirst, writers.Created[0].Identity.PositionLast, writers.Created[0].Identity.Kind, writers.Created[0].Identity.Run));
            Assert.All(writers.Created, writer => Assert.True(writer.Closed && writer.Disposed));
            Assert.Empty(result.Shortfalls);

            // Before a table's first file, its declared columns: 84 bytes, and the publisher's four columns.
            Assert.Equal(84 + 16 + "stream".Length + "fleet_db".Length, new RowSizeEstimates().GetBytesPerRow(Table, "fleet_db"));
        }

        [Fact]
        public async Task AOneGroupFile_IsCutIntoPartsBetweenRows_EachPartsBoundsNamingItsRows()
        {
            var (tables, group, readOrder) = ScenarioAsOneGroup();
            var writers = new RecordingWriterFactory(100);
            var result = await new StreamFileWriter(new FakeAdapterRowReader(tables), writers, Estimates(100)).WriteAsync(Settings(1_000), Table, Stream, [group], Cancellation);

            Assert.Equal([1, 2, 3, 4], result.Files.Select(file => file.Part));
            Assert.Equal([10L, 10L, 10L, 2L], result.Files.Select(file => file.Built.RowCount));
            Assert.Equal(readOrder, writers.Created.SelectMany(writer => writer.Rows).Select(row => row.Id));
            Assert.All(writers.Created.SelectMany(writer => writer.Rows), row => Assert.Equal(103L, row.Position));
            Assert.Equal(
                Enumerable.Range(1, 4).Select(part => OutputNames.StreamFile("LogRecords2", Generation, Token, 101, 103, part)),
                result.Files.Select(file => file.FileName));

            // Each part runs from after the previous part's last row through its own last row.
            Assert.Null(result.Files[0].Bounds.Part.After);
            for (var index = 1; index < result.Files.Count; index++)
            {
                Assert.Equal(result.Files[index - 1].Bounds.Part.Through, result.Files[index].Bounds.Part.After);
            }
            Assert.Equal(readOrder[^1], (long)result.Files[^1].Bounds.Part.Through.Key.Values[^1]);
            Assert.All(result.Files, file => Assert.Equal(group, Assert.Single(file.Bounds.Groups)));
        }

        [Fact]
        public async Task APartRebuiltFromItsBounds_ReadsItsOwnRows_WhenItsStatementsSplitDifferently()
        {
            var (tables, group, _) = ScenarioAsOneGroup();
            var built = new RecordingWriterFactory(100);
            var result = await new StreamFileWriter(new FakeAdapterRowReader(tables), built, Estimates(100)).WriteAsync(Settings(1_000), Table, Stream, [group], Cancellation);
            Assert.Equal(4, result.Files.Count);

            for (var index = 0; index < result.Files.Count; index++)
            {
                // Every read's first attempt times out before any row, and its second after one: splits and resumes the
                // build never met.
                var reader = new FakeAdapterRowReader(tables, attempt => attempt switch { 1 => 0, 2 => 1, _ => null });
                var rebuiltWriters = new RecordingWriterFactory(100);
                var bounds = StreamReadBounds.Parse(result.Files[index].Bounds.ToJson());
                var rebuilt = await new StreamFileWriter(reader, rebuiltWriters, new RowSizeEstimates()).RebuildAsync(Settings(1_000), Table, Stream, bounds, Cancellation);

                Assert.Equal(built.Created[index].Rows, Assert.Single(rebuiltWriters.Created).Rows);
                Assert.Equal((result.Files[index].FileName, result.Files[index].Part), (rebuilt.FileName, rebuilt.Part));
                Assert.Equal(built.Created[index].Identity, rebuiltWriters.Created[0].Identity);
                Assert.Contains(reader.Summaries, summary => summary.Splits > 0);
            }
        }

        [Fact]
        public async Task AFileOfSeveralGroups_IsntCut_AndOverrunsItsTargetWhenTheEstimateWasLow()
        {
            var (tables, groups) = Batches((40, 40), (40, 40));
            var writers = new RecordingWriterFactory(100);
            var result = await new StreamFileWriter(new FakeAdapterRowReader(tables), writers, Estimates(10)).WriteAsync(Settings(1_000), Table, Stream, groups, Cancellation);

            var file = Assert.Single(result.Files);
            Assert.Equal((80L, 1, (PartBounds)null), (file.Built.RowCount, file.Part, file.Bounds.Part));
            Assert.Equal(8_000, Assert.Single(writers.Created).EstimatedBytes);
        }

        [Fact]
        public async Task EachFile_TeachesTheEstimateItsTablesBytesPerRow()
        {
            // The declared columns' estimate first; then what the writers measured, 300 bytes a row here.
            var (tables, groups) = Batches((10, 10), (10, 10));
            var estimates = new RowSizeEstimates();
            Assert.Equal(84 + 16 + "stream".Length + "fleet_db".Length, estimates.GetBytesPerRow(Table, "fleet_db"));

            await new StreamFileWriter(new FakeAdapterRowReader(tables), new RecordingWriterFactory(300), estimates).WriteAsync(Settings(1L << 30), Table, Stream, groups, Cancellation);

            Assert.Equal(300, estimates.GetBytesPerRow(Table, "fleet_db"));
        }

        [Fact]
        public async Task AFilesGroups_StopBeforeTheirReadBoundsPassTheCap()
        {
            var (tables, groups) = Batches((1, 1), (1, 1), (1, 1), (1, 1), (1, 1));
            var cap = 2 * StreamReadBounds.MeasureGroup(groups[0]) + 1024 + 10;
            var result = await new StreamFileWriter(new FakeAdapterRowReader(tables), new RecordingWriterFactory(100), Estimates(100), cap).WriteAsync(Settings(1L << 30), Table, Stream, groups, Cancellation);
            Assert.Equal([(101L, 102L), (103L, 104L), (105L, 105L)], result.Files.Select(file => (file.FirstEntryId, file.LastEntryId)));
        }

        [Fact]
        public async Task AGroupWithFewerRowsThanRecorded_IsAShortfall_AndOneWithoutRowsMakesNoFile()
        {
            var (tables, groups) = Batches((10, 10), (10, 7), (5, 0));
            var result = await new StreamFileWriter(new FakeAdapterRowReader(tables), new RecordingWriterFactory(100), Estimates(100)).WriteAsync(Settings(1_500), Table, Stream, groups, Cancellation);
            Assert.Equal([101L, 102L], result.Files.Select(file => file.FirstEntryId));
            Assert.Equal([10L, 7L], result.Files.Select(file => file.Built.RowCount));
            Assert.Equal([new GroupShortfall("LogRecords2", 102, 102, 10, 7), new GroupShortfall("LogRecords2", 103, 103, 5, 0)], result.Shortfalls);
        }

        [Fact]
        public void APartsBounds_SliceItsStatements()
        {
            var statement = ReadStatement.ForWindow(Table, KeyRange.Closed(At(1, 0), At(2, 0)), null);
            var after = new ReadPosition(1, new OrderKey([At(1, 10), 5L]));
            var through = new ReadPosition(3, new OrderKey([At(1, 20), 9L]));
            var part = new PartBounds(2, after, through);
            Assert.Same(statement, StreamFileWriter.Slice(statement, 0, null));
            Assert.Null(StreamFileWriter.Slice(statement, 0, part));
            Assert.Equal(statement with { After = after.Key }, StreamFileWriter.Slice(statement, 1, part));
            Assert.Same(statement, StreamFileWriter.Slice(statement, 2, part));
            Assert.Equal(statement with { Through = through.Key }, StreamFileWriter.Slice(statement, 3, part));
            Assert.Null(StreamFileWriter.Slice(statement, 4, part));
            Assert.Equal(statement with { After = after.Key, Through = new OrderKey([At(1, 12), 7L]) }, StreamFileWriter.Slice(statement, 1, part with { Through = new ReadPosition(1, new OrderKey([At(1, 12), 7L])) }));
        }

        static StreamReadBounds SampleBounds()
        {
            var stamp = Stamp.AddTicks(1_234_567);
            ManifestEntry[] entries =
            [
                new(101, "LogRecords2", "LogRecordProcessor2", GcapManifestEntry.BatchEntryKind, 77, 14, stamp, stamp.AddTicks(1), null, null, At(10, 0), At(10, 30).AddTicks(9), GcapLocatorKind.Window, null, stamp.AddSeconds(1)),
                new(102, "LogRecords2", "LogRecordProcessor2", GcapManifestEntry.BatchEntryKind, null, 13, stamp, stamp, stamp.AddDays(-1), stamp.AddTicks(3), Day.AddHours(-1), At(11, 0), GcapLocatorKind.WindowAndDeviceRanges,
                    GcapLocatorCodec.Encode(GcapLocator.ForDeviceRanges([new GcapDeviceRange(3, Day.AddHours(-1), Day.AddMinutes(-30))])), stamp.AddSeconds(2)),
                new(103, "LogRecords2", "LogRecordProcessor2", GcapManifestEntry.BatchEntryKind, null, 5, stamp, stamp, null, null, At(6, 0), At(16, 30), GcapLocatorKind.MergedWindows,
                    GcapLocatorCodec.Encode(GcapLocator.ForWindows([new GcapKeyWindow(At(6, 0), At(6, 10)), new GcapKeyWindow(At(14, 0), At(16, 30))])), stamp.AddSeconds(4)),
            ];
            var uuid = Guid.Parse("8f14e45f-ceea-467a-9575-4a1b2c3d4e5f");
            return new StreamReadBounds("LogRecords2", "LogRecordProcessor2", [new EntryGroup(entries)],
                new PartBounds(2, new ReadPosition(1, new OrderKey([At(10, 5).AddTicks(3), 1015L])), new ReadPosition(3, new OrderKey([uuid, At(10, 40).AddTicks(7)]))));
        }

        [Fact]
        public void ReadBounds_RoundTripExactly()
        {
            var bounds = SampleBounds();
            var json = bounds.ToJson();
            var parsed = StreamReadBounds.Parse(json);
            Assert.Equal(json, parsed.ToJson());
            Assert.Equal(bounds.Part, parsed.Part);
            var entries = bounds.Groups[0].Entries;
            var parsedEntries = parsed.Groups[0].Entries;
            Assert.Equal(entries.Select(entry => entry with { Locator = null }), parsedEntries.Select(entry => entry with { Locator = null }));
            Assert.Equal(entries.Select(entry => entry.Locator == null ? null : Convert.ToBase64String(entry.Locator)), parsedEntries.Select(entry => entry.Locator == null ? null : Convert.ToBase64String(entry.Locator)));
            Assert.Equal(At(10, 40).AddTicks(7), parsed.Part.Through.Key.Values[1]);
            Assert.Contains("\"plan\":1", json);
        }

        [Fact]
        public void ReadBounds_RefuseWhatThisReleaseDidntWrite()
        {
            var json = SampleBounds().ToJson();
            void Refused(string damaged, string expected) => Assert.Contains(expected, Assert.Throws<InvalidDataException>(() => StreamReadBounds.Parse(damaged)).Message);
            Refused(json.Replace("\"version\":1", "\"version\":2"), "layout version 2");
            Refused(json.Replace("\"plan\":1", "\"plan\":2"), "plan version 2");
            Refused(json.Replace("{\"version\":1", "{\"extra\":0,\"version\":1"), "a field this release doesn't know: extra");
            Refused(json.Replace("\"service\":\"LogRecordProcessor2\",", string.Empty), "has no service");
            Refused(json.Replace("\"position\":103", "\"position\":102"), "doesn't end with that entry");
            Refused(json.Replace("\"number\":2", "\"number\":1"), "only the first, reads from its group's start");
            Refused(json.Replace("\"locator_kind\":4", "\"locator_kind\":9"), "isn't a locator kind");
            Refused("[]", "isn't a JSON object");

            var bounds = SampleBounds();
            Assert.Throws<ArgumentException>(() => (bounds with { Groups = [bounds.Groups[0], new EntryGroup([bounds.Groups[0].Entries[^1] with { Id = 104 }])] }).ToJson());
            Assert.Throws<ArgumentException>(() => (bounds with { Part = bounds.Part with { After = null } }).ToJson());
        }
    }
}
