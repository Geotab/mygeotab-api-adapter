using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The volume databases' model, on its first two days: what the generator writes must be what the adapter could have
    /// written, and the same on every run.
    /// </summary>
    public sealed class VolumeModelTests
    {
        static readonly DateTime T0 = new(2026, 10, 27, 5, 37, 12, DateTimeKind.Unspecified);

        [Fact]
        public void TheBatches_HoldWhatAFeedCouldReturn()
        {
            var model = new VolumeModel(T0, 17);
            var days = model.BatchesByDay(VolumeModel.LogRecords).Take(2).ToList();
            var batches = days.SelectMany(day => day).ToList();
            var rows = batches.SelectMany(batch => batch.Rows).ToList();

            Assert.Equal(new DateTime(2026, 10, 12, 5, 0, 0), model.Start);
            Assert.All(batches, batch => Assert.InRange(batch.Rows.Count, 1, VolumeModel.FeedResultsLimit));
            Assert.Equal(Enumerable.Range(0, rows.Count).Select(i => VolumeModel.LogRecords.FirstId + i), rows.Select(row => row.Id));
            // A batch is made at its poll, after its rows have arrived, which is at least five seconds after their time.
            Assert.All(batches, batch => Assert.All(batch.Rows, row => Assert.True(row.DateTime <= batch.Created - TimeSpan.FromSeconds(5), $"{row.DateTime:O} in a batch made at {batch.Created:O}.")));
            Assert.Equal(batches.Select(batch => batch.Created).Order(), batches.Select(batch => batch.Created));
            Assert.All(rows, row => Assert.Equal(DateTimeKind.Unspecified, row.DateTime.Kind));
            // A device's records each have their own DateTime (the adapter stores two at one DateTime too, but the model
            // makes none).
            Assert.Equal(rows.Count, rows.Select(row => (row.Device, row.DateTime)).Distinct().Count());
        }

        [Fact]
        public void OnlyTheDevicesThatGoOfflineOrUploadLate_SendRecordsHoursOld()
        {
            var model = new VolumeModel(T0, 17);
            var batches = model.BatchesByDay(VolumeModel.StatusData).Take(2).SelectMany(day => day).ToList();
            var late = batches.SelectMany(batch => batch.Rows.Where(row => batch.Created - row.DateTime > TimeSpan.FromMinutes(5))).ToList();

            Assert.All(late, row => Assert.NotEqual(VolumeModel.DeviceKind.Online, VolumeModel.KindOf(VolumeModel.StatusData, row.Device)));
            Assert.Contains(late, row => VolumeModel.KindOf(VolumeModel.StatusData, row.Device) == VolumeModel.DeviceKind.OfflineDaily);
            Assert.Contains(late, row => VolumeModel.KindOf(VolumeModel.StatusData, row.Device) == VolumeModel.DeviceKind.DayLate);
            // About 333 records a device a day; a day-late device's first day reaches the feed on the second.
            var perDeviceDay = batches.SelectMany(batch => batch.Rows).Count() / (double)VolumeModel.DeviceCount / 2;
            Assert.InRange(perDeviceDay, 300, 340);
        }

        [Fact]
        public void TheLastDay_HoldsTheOutageAndItsCatchUp_AndTheContinuousDayLateDelivery()
        {
            var model = new VolumeModel(T0, 17);
            var lastDay = model.BatchesByDay(VolumeModel.FaultData).Last();
            var (outageFrom, outageTo) = model.Outage;

            // Nothing is fetched while the feeds are down; the catch-up comes first, in full pages, then the polls.
            Assert.DoesNotContain(lastDay, batch => batch.Created > outageFrom && batch.Created < outageTo);
            var afterOutage = lastDay.Where(batch => batch.Created >= outageTo).ToList();
            Assert.Contains(afterOutage[0].Rows, row => outageTo - row.DateTime > TimeSpan.FromHours(3));
            Assert.All(lastDay, batch => Assert.InRange(batch.Rows.Count, 1, VolumeModel.FeedResultsLimit));
            Assert.All(lastDay, batch => Assert.True(batch.Created < model.T0));

            // The day-late devices' records due a day later in E2 arrive then, not in a daily upload; the rest still upload
            // daily, some of them in E2.
            var (continuousFrom, continuousTo) = model.ContinuousLate;
            var continuous = lastDay
                .SelectMany(batch => batch.Rows.Where(row => VolumeModel.KindOf(VolumeModel.FaultData, row.Device) == VolumeModel.DeviceKind.DayLate && row.DateTime.AddHours(24) >= continuousFrom && row.DateTime.AddHours(24) < continuousTo).Select(row => batch.Created - row.DateTime))
                .ToList();
            Assert.NotEmpty(continuous);
            Assert.All(continuous, age => Assert.InRange(age, TimeSpan.FromHours(24) + TimeSpan.FromSeconds(5), TimeSpan.FromHours(24) + TimeSpan.FromSeconds(131)));
        }

        [Fact]
        public void TheModel_IsTheSameOnEveryRun()
        {
            static List<VolumeModel.Row> FirstDay(VolumeModel model) => model.BatchesByDay(VolumeModel.FaultData).First().SelectMany(batch => batch.Rows).ToList();

            Assert.Equal(FirstDay(new VolumeModel(T0, 17)), FirstDay(new VolumeModel(T0, 17)));
            Assert.NotEqual(FirstDay(new VolumeModel(T0, 17)), FirstDay(new VolumeModel(T0, 18)));
        }
    }
}
