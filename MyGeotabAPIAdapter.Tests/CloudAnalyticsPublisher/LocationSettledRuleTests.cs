using Microsoft.Extensions.Time.Testing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using MyGeotabAPIAdapter.Database;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;
using static MyGeotabAPIAdapter.Tests.ReadPlanScenario;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The settled rule for location intents, on a fake clock: pending until settled; fulfilled only at the full count;
    /// short only once the count has held for the hold time; superseded only once a later intent has been fulfilled for
    /// the grace period; and the stream stopping at its first unsettled intent.
    /// </summary>
    public sealed class LocationSettledRuleTests
    {
        const string Table = "StatusDataLocations2";

        static readonly TimeSpan JustUnder = LocationSettledRule.HoldTime - TimeSpan.FromSeconds(1);

        static ManifestEntry Intent(long id, int count) => new(
            id, Table, "StatusDataLocationService2", GcapManifestEntry.LocationIntentEntryKind, null, count,
            StampOf(id), StampOf(id), null, null, At(1, 0), At(1, 10), GcapLocatorKind.None, null, Stamp);

        static DateTime StampOf(long id) => Stamp.AddSeconds(id);

        static Dictionary<DateTime, long> Rows(params (long Id, long Rows)[] counts) => counts.ToDictionary(count => StampOf(count.Id), count => count.Rows);

        static (IntentOutcome Outcome, long Rows)[] Outcomes(IReadOnlyList<SettledIntent> settled) => settled.Select(intent => (intent.Outcome, intent.Rows)).ToArray();

        [Fact]
        public void AnIntent_IsFulfilledOnlyAtItsFullCount()
        {
            var rule = new LocationSettledRule(Table, new FakeTimeProvider());
            ManifestEntry[] intents = [Intent(1, 3)];

            Assert.Empty(rule.Settle(intents, Rows()));
            Assert.Empty(rule.Settle(intents, Rows((1, 2))));
            Assert.Equal([(IntentOutcome.Fulfilled, 3L)], Outcomes(rule.Settle(intents, Rows((1, 3)))));
            // More than it targeted: another intent's update wrote the same stamp.
            Assert.Equal([(IntentOutcome.Fulfilled, 4L)], Outcomes(rule.Settle(intents, Rows((1, 4)))));
        }

        [Fact]
        public void AShortCount_SettlesOnlyOnceItHasHeldForTheHoldTime()
        {
            var clock = new FakeTimeProvider();
            var rule = new LocationSettledRule(Table, clock);
            ManifestEntry[] intents = [Intent(1, 3)];

            Assert.Empty(rule.Settle(intents, Rows((1, 2))));
            clock.Advance(JustUnder);
            Assert.Empty(rule.Settle(intents, Rows((1, 2))));
            clock.Advance(TimeSpan.FromSeconds(1));
            var settled = Assert.Single(rule.Settle(intents, Rows((1, 2))));
            Assert.Equal((IntentOutcome.Short, 2L), (settled.Outcome, settled.Rows));
            Assert.Same(intents[0], settled.Entry);
        }

        [Fact]
        public void AShortCountThatChanges_StartsItsHoldTimeAgain()
        {
            var clock = new FakeTimeProvider();
            var rule = new LocationSettledRule(Table, clock);
            ManifestEntry[] intents = [Intent(1, 3)];

            Assert.Empty(rule.Settle(intents, Rows((1, 2))));
            clock.Advance(TimeSpan.FromMinutes(5));
            Assert.Empty(rule.Settle(intents, Rows((1, 1))));
            clock.Advance(TimeSpan.FromMinutes(5));
            Assert.Empty(rule.Settle(intents, Rows((1, 1))));
            clock.Advance(TimeSpan.FromMinutes(5));
            Assert.Equal([(IntentOutcome.Short, 1L)], Outcomes(rule.Settle(intents, Rows((1, 1)))));
        }

        [Fact]
        public void AnIntentWithNoRows_IsSupersededOnlyOnceALaterIntentHasBeenFulfilledForTheGracePeriod()
        {
            var clock = new FakeTimeProvider();
            var rule = new LocationSettledRule(Table, clock);
            ManifestEntry[] intents = [Intent(1, 3), Intent(2, 2)];

            Assert.Empty(rule.Settle(intents, Rows((2, 2))));
            clock.Advance(JustUnder);
            Assert.Empty(rule.Settle(intents, Rows((2, 2))));
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal([(IntentOutcome.Superseded, 0L), (IntentOutcome.Fulfilled, 2L)], Outcomes(rule.Settle(intents, Rows((2, 2)))));
        }

        [Fact]
        public void TheHoldAndTheGrace_RunOnTheMonotonicTimestamp_NotTheWallClock()
        {
            var clock = new ObservableTimeProvider();
            var shortRule = new LocationSettledRule(Table, clock);
            var supersededRule = new LocationSettledRule(Table, clock);
            ManifestEntry[] shortIntent = [Intent(1, 3)];
            ManifestEntry[] supersededIntents = [Intent(2, 3), Intent(3, 2)];

            Assert.Empty(shortRule.Settle(shortIntent, Rows((1, 2))));
            Assert.Empty(supersededRule.Settle(supersededIntents, Rows((3, 2))));
            // A wall clock corrected a day forward ends neither wait.
            clock.JumpWallClock(TimeSpan.FromDays(1));
            Assert.Empty(shortRule.Settle(shortIntent, Rows((1, 2))));
            Assert.Empty(supersededRule.Settle(supersededIntents, Rows((3, 2))));
            // Nor does one corrected back past where it started hold either wait beyond its time.
            clock.JumpWallClock(TimeSpan.FromHours(-25));
            clock.Advance(LocationSettledRule.HoldTime);
            Assert.Equal([(IntentOutcome.Short, 2L)], Outcomes(shortRule.Settle(shortIntent, Rows((1, 2)))));
            Assert.Equal([(IntentOutcome.Superseded, 0L), (IntentOutcome.Fulfilled, 2L)], Outcomes(supersededRule.Settle(supersededIntents, Rows((3, 2)))));
        }

        [Fact]
        public void TwoEmptyIntentsInARow_AreBothSuperseded_ByALaterIntentFulfilledForTheHoldTime()
        {
            var clock = new FakeTimeProvider();
            var rule = new LocationSettledRule(Table, clock);
            ManifestEntry[] intents = [Intent(1, 3), Intent(2, 2), Intent(3, 1)];

            Assert.Empty(rule.Settle(intents, Rows((3, 1))));
            clock.Advance(LocationSettledRule.HoldTime);
            Assert.Equal([IntentOutcome.Superseded, IntentOutcome.Superseded, IntentOutcome.Fulfilled], rule.Settle(intents, Rows((3, 1))).Select(intent => intent.Outcome));
        }

        [Fact]
        public void AnIntentWithNoRows_WaitsWhileNoLaterIntentIsFulfilled()
        {
            var clock = new FakeTimeProvider();
            var rule = new LocationSettledRule(Table, clock);

            Assert.Empty(rule.Settle([Intent(1, 3)], Rows()));
            clock.Advance(TimeSpan.FromHours(1));
            Assert.Empty(rule.Settle([Intent(1, 3)], Rows()));

            // A later intent that's only short doesn't supersede it.
            ManifestEntry[] intents = [Intent(1, 3), Intent(2, 2)];
            Assert.Empty(rule.Settle(intents, Rows((2, 1))));
            clock.Advance(TimeSpan.FromHours(1));
            Assert.Empty(rule.Settle(intents, Rows((2, 1))));
        }

        [Fact]
        public void ALaterIntentSeenFulfilled_StillSupersedes_AfterItsCountFalls()
        {
            var clock = new FakeTimeProvider();
            var rule = new LocationSettledRule(Table, clock);
            ManifestEntry[] intents = [Intent(1, 3), Intent(2, 2), Intent(3, 1)];

            Assert.Empty(rule.Settle(intents, Rows((2, 2))));
            clock.Advance(LocationSettledRule.HoldTime);
            // The third intent has since re-stamped one of the second's rows.
            Assert.Equal([IntentOutcome.Superseded], rule.Settle(intents, Rows((2, 1), (3, 1))).Select(intent => intent.Outcome));
        }

        [Fact]
        public void AShortCountThatFallsToNone_IsNotShort()
        {
            var clock = new FakeTimeProvider();
            var rule = new LocationSettledRule(Table, clock);
            ManifestEntry[] intents = [Intent(1, 3)];

            Assert.Empty(rule.Settle(intents, Rows((1, 2))));
            clock.Advance(LocationSettledRule.HoldTime);
            Assert.Empty(rule.Settle(intents, Rows()));
            Assert.Empty(rule.Settle(intents, Rows((1, 2))));
        }

        [Fact]
        public void TheStream_StopsAtItsFirstUnsettledIntent()
        {
            var rule = new LocationSettledRule(Table, new FakeTimeProvider());
            ManifestEntry[] intents = [Intent(1, 1), Intent(2, 2), Intent(3, 1)];

            var settled = rule.Settle(intents, Rows((1, 1), (2, 1), (3, 1)));
            Assert.Equal([1L], settled.Select(intent => intent.Entry.Id));
        }

        [Fact]
        public void AnIntentOfNoRows_IsFulfilledAtOnce()
        {
            var rule = new LocationSettledRule(Table, new FakeTimeProvider());
            Assert.Equal([(IntentOutcome.Fulfilled, 0L)], Outcomes(rule.Settle([Intent(1, 0)], Rows())));
        }

        [Fact]
        public void ARestart_StartsTheHoldTimeAgain()
        {
            var clock = new FakeTimeProvider();
            ManifestEntry[] intents = [Intent(1, 3)];
            Assert.Empty(new LocationSettledRule(Table, clock).Settle(intents, Rows((1, 2))));
            clock.Advance(LocationSettledRule.HoldTime);

            var restarted = new LocationSettledRule(Table, clock);
            Assert.Empty(restarted.Settle(intents, Rows((1, 2))));
            clock.Advance(LocationSettledRule.HoldTime);
            Assert.Equal([(IntentOutcome.Short, 2L)], Outcomes(restarted.Settle(intents, Rows((1, 2)))));
        }

        [Fact]
        public void WhatItSawBeforeTheCursor_IsForgotten()
        {
            var clock = new FakeTimeProvider();
            var rule = new LocationSettledRule(Table, clock);
            Assert.Empty(rule.Settle([Intent(1, 3), Intent(2, 1)], Rows((1, 2))));
            clock.Advance(LocationSettledRule.HoldTime);

            // The cursor moved past the first intent, so a later look at it starts again.
            Assert.Empty(rule.Settle([Intent(2, 1)], Rows()));
            Assert.Empty(rule.Settle([Intent(1, 3), Intent(2, 1)], Rows((1, 2))));
        }

        [Fact]
        public void AnEntryThatIsntThisStreamsIntent_IsRefused()
        {
            var rule = new LocationSettledRule(Table, new FakeTimeProvider());
            var batch = Intent(1, 1) with { EntryKind = GcapManifestEntry.BatchEntryKind };
            Assert.Throws<InvalidDataException>(() => rule.Settle([batch], Rows()));
            var other = Intent(2, 1) with { TableName = "FaultDataLocations2" };
            Assert.Throws<ArgumentException>(() => rule.Settle([other], Rows()));
            Assert.Empty(rule.Settle([], Rows()));
        }
    }
}
