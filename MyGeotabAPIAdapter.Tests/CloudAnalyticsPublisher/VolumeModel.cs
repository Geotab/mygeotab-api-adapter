using System;
using System.Collections.Generic;
using System.Linq;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The volume databases' model of a fleet and its feeds: which records exist, when each reaches the adapter's feed,
    /// and how the feed cuts them into batches, including the last day's episodes: continuous day-late delivery, an
    /// adapter outage and its catch-up. Pure arithmetic over a seed, so a database can be filled again identically. Every
    /// number is an assumption, stated with its basis in the measurements' notes.
    /// </summary>
    sealed class VolumeModel
    {
        /// <summary>The fleet's size.</summary>
        public const int DeviceCount = 4_000;

        /// <summary>The first device's id.</summary>
        public const long FirstDeviceId = 7_720_000_001;

        /// <summary>The most rows a feed call returns, so the most in a batch: the processors' feed limit.</summary>
        public const int FeedResultsLimit = 50_000;

        /// <summary>The days of data, ending at <see cref="T0"/>, unless a smaller model is asked for.</summary>
        public const int DefaultDays = 15;

        /// <summary>How often each feed polls, the adapter's default.</summary>
        public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(10);

        /// <summary>The time from a fetch to its batch's rows' RecordCreationTimeUtc, per page of the fetch.</summary>
        public static readonly TimeSpan CreationDelay = TimeSpan.FromMilliseconds(200);

        /// <summary>How long an online device's record takes to reach the feed: between these.</summary>
        static readonly (int From, int To) OnlineLatencySeconds = (5, 120);

        /// <summary>A device that goes offline once a day stays offline for between these.</summary>
        static readonly (int From, int To) OfflineHours = (1, 6);

        /// <summary>A day-late device spreads each day's upload over this, oldest record first.</summary>
        static readonly TimeSpan UploadSpread = TimeSpan.FromMinutes(10);

        /// <summary>A day-late device's delay when it delivers continuously.</summary>
        static readonly TimeSpan DayLate = TimeSpan.FromHours(24);

        /// <summary>LogRecords2's feed: a record per device every 260 seconds on average, 333 a day.</summary>
        public static readonly Feed LogRecords = new("LogRecords2", TimeSpan.FromSeconds(260), 7_720_000_000_000, 1, 0);

        /// <summary>StatusData2's feed: as many as LogRecords2's, on their own phases.</summary>
        public static readonly Feed StatusData = new("StatusData2", TimeSpan.FromSeconds(260), 7_730_000_000_000, 2, 0);

        /// <summary>FaultData2's feed: one per 100 log records.</summary>
        public static readonly Feed FaultData = new("FaultData2", TimeSpan.FromSeconds(26_000), 7_740_000_000_000, 3, 0);

        /// <summary>BinaryData2's feed: one per 100 log records, keyed by uuid.</summary>
        public static readonly Feed BinaryData = new("BinaryData2", TimeSpan.FromSeconds(26_000), 7_750_000_000_000, 4, 0);

        /// <summary>AuditLogs2's feed: 2,000 a day from 20 users, keyed by uuid, no device.</summary>
        public static readonly Feed AuditLogs = new("AuditLogs2", TimeSpan.FromSeconds(864), 7_760_000_000_000, 5, 20);

        /// <summary>Every modelled feed.</summary>
        public static readonly IReadOnlyList<Feed> Feeds = [LogRecords, StatusData, FaultData, BinaryData, AuditLogs];

        /// <summary>
        /// The model ending at <paramref name="t0"/>, floored to the hour, its draws from <paramref name="seed"/>: by
        /// default the full fleet over the full span; a smaller one smokes the generator and the harness.
        /// </summary>
        public VolumeModel(DateTime t0, int seed, int devices = DeviceCount, int days = DefaultDays)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(days, 2);
            T0 = DateTime.SpecifyKind(new DateTime(t0.Ticks - t0.Ticks % TimeSpan.TicksPerHour), DateTimeKind.Unspecified);
            Seed = seed;
            Devices = devices;
            Span = TimeSpan.FromDays(days);
        }

        /// <summary>The fleet's size.</summary>
        public int Devices { get; }

        /// <summary>The days of data, ending at <see cref="T0"/>.</summary>
        public TimeSpan Span { get; }

        /// <summary>The end of the data: the generation's start, floored to the hour.</summary>
        public DateTime T0 { get; }

        /// <summary>The seed every draw derives from.</summary>
        public int Seed { get; }

        /// <summary>The start of the data.</summary>
        public DateTime Start => T0 - Span;

        /// <summary>Episode E2: day-late devices deliver continuously, each record a day after its time.</summary>
        public (DateTime From, DateTime To) ContinuousLate => (T0.AddHours(-18), T0.AddHours(-12));

        /// <summary>Episode E3: the feeds stop, then catch up from the episode's end in full pages.</summary>
        public (DateTime From, DateTime To) Outage => (T0.AddHours(-12), T0.AddHours(-8));

        /// <summary>
        /// A modelled feed: its table, how often each of its sources (the devices, or <paramref name="Users"/> users for
        /// AuditLogs2) records, its first row id, and its draws' offset.
        /// </summary>
        public sealed record Feed(string TableName, TimeSpan Interval, long FirstId, int SeedOffset, int Users)
        {
            /// <summary>Whether the table is keyed by uuid.</summary>
            public bool UuidIds => SeedOffset >= 4;

            /// <summary>Whether its rows belong to devices.</summary>
            public bool HasDevices => Users == 0;
        }

        /// <summary>How many sources <paramref name="feed"/> has in this model.</summary>
        public int SourcesOf(Feed feed) => feed.HasDevices ? Devices : feed.Users;

        /// <summary>
        /// A row of a batch: its id in feed order (a uuid is made from it for the uuid tables), its source's number
        /// from 0, its slot on the source, and its time.
        /// </summary>
        public readonly record struct Row(long Id, int Device, long Slot, DateTime DateTime);

        /// <summary>
        /// A batch: the poll that fetched it (its number from <see cref="Start"/>; a catch-up page takes a poll's place),
        /// its part of that poll's rows, the RecordCreationTimeUtc its rows carry, and its rows in feed order.
        /// </summary>
        public sealed record Batch(long Poll, int Part, DateTime Created, IReadOnlyList<Row> Rows);

        /// <summary>How a device's records reach the feed.</summary>
        public enum DeviceKind { Online, OfflineDaily, DayLate }

        /// <summary>
        /// 90% of devices are online, 8% go offline once a day, 2% are day-late; the same for every feed. AuditLogs2's
        /// users are online.
        /// </summary>
        public static DeviceKind KindOf(Feed feed, int device) => feed.HasDevices == false ? DeviceKind.Online : (device % 50) switch
        {
            0 => DeviceKind.DayLate,
            <= 4 => DeviceKind.OfflineDaily,
            _ => DeviceKind.Online,
        };

        /// <summary>Device <paramref name="device"/>'s id, from 0.</summary>
        public static long DeviceId(int device) => FirstDeviceId + device;

        /// <summary>The uuid a uuid table's row takes, from its id: the same on every run.</summary>
        public static Guid UuidOf(long id) => new(unchecked((int)(id >> 32)), unchecked((short)(id >> 16)), unchecked((short)id), 0x9a, 0x6c, 0x0f, 0x3e, 0x42, 0x5b, 0x7d, 0x11);

        /// <summary>
        /// <paramref name="feed"/>'s batches, a day's at a time: each list holds the batches fetched in that day, in feed
        /// order, ids given in that order. A record reaches the feed only once it has arrived, so a late one is in a later
        /// day's list; one that hasn't arrived by <see cref="T0"/> is in none. The episodes all fall in the last day.
        /// </summary>
        public IEnumerable<IReadOnlyList<Batch>> BatchesByDay(Feed feed)
        {
            var pending = new List<(DateTime Arrival, int Device, long Slot, DateTime DateTime)>();
            var nextId = feed.FirstId;
            var days = (int)Span.TotalDays;
            for (var day = 0; day < days; day++)
            {
                var dayStart = Start.AddDays(day);
                var dayEnd = dayStart.AddDays(1);
                for (var device = 0; device < SourcesOf(feed); device++)
                {
                    foreach (var (slot, dateTime) in SlotsOf(feed, device, dayStart, dayEnd))
                    {
                        pending.Add((ArrivalOf(feed, device, slot, dateTime, day), device, slot, dateTime));
                    }
                }

                // Every record that reached the feed by the day's end is known now: none of a later day can arrive before
                // it is recorded. The last day stops at T0.
                var last = day == days - 1;
                var until = last ? T0 : dayEnd;
                var due = pending.Where(record => record.Arrival < until).OrderBy(record => record.Arrival).ThenBy(record => record.Device).ThenBy(record => record.Slot).ToList();
                pending.RemoveAll(record => record.Arrival < until);
                if (last)
                {
                    pending.Clear();
                }
                var batches = new List<Batch>();
                // A record arriving just before midnight is fetched by the poll at midnight; only T0 cuts the feed off.
                foreach (var (poll, records) in Fetches(due, last ? T0 : DateTime.MaxValue))
                {
                    var part = 0;
                    foreach (var chunk in records.Chunk(FeedResultsLimit))
                    {
                        var rows = chunk.Select(record => new Row(nextId++, record.Device, record.Slot, record.DateTime)).ToList();
                        batches.Add(new Batch(poll, part, PollTime(poll) + CreationDelay * (part + 1), rows));
                        part++;
                    }
                }
                yield return batches;
            }
        }

        /// <summary>The time poll <paramref name="poll"/> ran.</summary>
        public DateTime PollTime(long poll) => Start + PollInterval * poll;

        // A source's slots whose times fall in the day, from the slot before the day's first, whose jitter can carry it
        // past midnight; a slot's time is fixed by its own draw, so a slot falls in exactly one day. Within three quarters
        // of its slot, so a source's records never share a time.
        IEnumerable<(long Slot, DateTime DateTime)> SlotsOf(Feed feed, int device, DateTime dayStart, DateTime dayEnd)
        {
            var phase = Unit(feed.SeedOffset, device, -1, Purpose.Phase) * feed.Interval.TotalSeconds;
            var first = (long)Math.Floor(((dayStart - Start).TotalSeconds - phase) / feed.Interval.TotalSeconds) - 1;
            for (var slot = Math.Max(0, first); ; slot++)
            {
                var seconds = phase + slot * feed.Interval.TotalSeconds + Unit(feed.SeedOffset, device, slot, Purpose.Jitter) * feed.Interval.TotalSeconds * 0.75;
                var dateTime = Start.AddMilliseconds(Math.Floor(seconds * 1000));
                if (dateTime >= dayEnd)
                {
                    yield break;
                }
                if (dateTime >= dayStart)
                {
                    yield return (slot, dateTime);
                }
            }
        }

        // When a record reaches the feed. A device's offline hours and upload time are its own, the same for every feed:
        // an offline device holds all its data. What a device held it sends oldest first, so the records it uploads
        // reach the feed in the order of their times, spread over the online latency's span or the day's upload.
        DateTime ArrivalOf(Feed feed, int device, long slot, DateTime dateTime, int day)
        {
            var latencySpan = OnlineLatencySeconds.To - OnlineLatencySeconds.From;
            var latency = OnlineLatencySeconds.From + Unit(feed.SeedOffset, device, slot, Purpose.Latency) * latencySpan;
            var dayStart = Start.AddDays(day);
            switch (KindOf(feed, device))
            {
                case DeviceKind.OfflineDaily:
                    var offlineFrom = dayStart.AddSeconds(Unit(0, device, day, Purpose.OfflineFrom) * 86_400);
                    var offlineTo = offlineFrom.AddSeconds((OfflineHours.From + Unit(0, device, day, Purpose.OfflineHours) * (OfflineHours.To - OfflineHours.From)) * 3600);
                    if (dateTime >= offlineFrom && dateTime < offlineTo)
                    {
                        var held = (dateTime - offlineFrom) / (offlineTo - offlineFrom);
                        return offlineTo.AddSeconds(OnlineLatencySeconds.From + held * latencySpan);
                    }
                    return dateTime.AddSeconds(latency);
                case DeviceKind.DayLate:
                    var continuous = dateTime + DayLate;
                    if (continuous >= ContinuousLate.From && continuous < ContinuousLate.To)
                    {
                        return continuous.AddSeconds(latency);
                    }
                    var upload = Unit(0, device, -1, Purpose.Upload) * 86_400;
                    var ofTheDay = (dateTime - dayStart) / TimeSpan.FromDays(1);
                    return Start.AddDays(day + 1).AddSeconds(upload + ofTheDay * UploadSpread.TotalSeconds);
                default:
                    return dateTime.AddSeconds(latency);
            }
        }

        // The fetches of the day's due records, in feed order, those of polls before until: each record's poll is the first
        // at or after its arrival, except in the outage, whose records the feed returns from the outage's end in full
        // pages, one a poll, and whose catch-up the records arriving meanwhile follow.
        IEnumerable<(long Poll, IReadOnlyList<(DateTime Arrival, int Device, long Slot, DateTime DateTime)> Records)> Fetches(List<(DateTime Arrival, int Device, long Slot, DateTime DateTime)> due, DateTime until)
        {
            var held = due.Where(record => record.Arrival >= Outage.From && record.Arrival < Outage.To).ToList();
            var resumed = PollOf(Outage.To);
            var pages = held.Chunk(FeedResultsLimit).ToList();
            var caughtUp = resumed + pages.Count - 1;
            var byPoll = due.Except(held)
                .GroupBy(record => held.Count != 0 && PollOf(record.Arrival) >= resumed && PollOf(record.Arrival) <= caughtUp ? caughtUp + 1 : PollOf(record.Arrival))
                .Where(poll => PollTime(poll.Key) < until)
                .Select(poll => (Poll: poll.Key, Records: (IReadOnlyList<(DateTime, int, long, DateTime)>)poll.ToList()));
            return pages.Select((page, index) => (Poll: resumed + index, Records: (IReadOnlyList<(DateTime, int, long, DateTime)>)page))
                .Concat(byPoll)
                .OrderBy(fetch => fetch.Poll)
                .ToList();
        }

        // The first poll at or after a record's arrival, which returns it.
        long PollOf(DateTime arrival) => (long)Math.Ceiling((arrival - Start).Ticks / (double)PollInterval.Ticks);

        /// <summary>What a draw is for, so draws on the same key differ.</summary>
        public enum Purpose { Phase = 1, Jitter, Latency, Spread, Upload, OfflineFrom, OfflineHours, Other }

        /// <summary>
        /// A draw in [0, 1) fixed by its key (a feed's offset, or 0 for a device's own; a device; a slot or a day, or -1;
        /// and its purpose), the same on every run and in whichever day's pass asks for it: SplitMix64 over the key.
        /// </summary>
        public double Unit(int feedOffset, long device, long slotOrDay, Purpose purpose)
        {
            unchecked
            {
                var x = (ulong)Seed * 0x9E3779B97F4A7C15UL;
                x ^= (ulong)feedOffset * 0xBF58476D1CE4E5B9UL + (ulong)device * 0x94D049BB133111EBUL;
                x ^= (ulong)slotOrDay * 0xD6E8FEB86659FD93UL + (ulong)purpose * 0xA0761D6478BD642FUL;
                x ^= x >> 30;
                x *= 0xBF58476D1CE4E5B9UL;
                x ^= x >> 27;
                x *= 0x94D049BB133111EBUL;
                x ^= x >> 31;
                return (x >> 11) * (1.0 / (1UL << 53));
            }
        }
    }
}
