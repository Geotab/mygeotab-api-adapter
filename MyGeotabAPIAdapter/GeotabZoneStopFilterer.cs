using Geotab.Checkmate.ObjectModel;
using Geotab.Checkmate.ObjectModel.Exceptions;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.MyGeotabAPI;
using MyGeotabAPIAdapter.Services;
using NLog;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MyGeotabAPIAdapter
{
    /// <summary>
    /// A class that is used to filter-out <see cref="ExceptionEvent"/>s of <see cref="ExceptionRuleBaseType.ZoneStop"/> <see cref="Rule"/>s when <see cref="AdapterConfiguration.TrackZoneStops"/> is <c>false</c>. The <see cref="ExceptionEvent"/>s returned by the ExceptionEvent feed only carry the Id of their <see cref="Rule"/>, so the <see cref="Rule"/>'s type comes from the <see cref="Rule"/> cache, which leaves <see cref="ExceptionRuleBaseType.ZoneStop"/> <see cref="Rule"/>s out and remembers which ones it left out. A <see cref="Rule"/> that the cache doesn't know (e.g. one created since the cache's last update) is looked up via the MyGeotab API once, and the result is remembered for the life of the process.
    /// </summary>
    internal class GeotabZoneStopFilterer : IGeotabZoneStopFilterer
    {
        static string CurrentClassName { get => nameof(GeotabZoneStopFilterer); }

        // How the awaiter's log lines describe the wait for the Rule cache, if ExceptionEventProcessor2 counts as paused for database maintenance during it.
        const string RuleCacheWaitDescription = "for the Rule cache to be populated";

        readonly IAdapterConfiguration adapterConfiguration;
        readonly IBackgroundServiceAwaiter<ExceptionEventProcessor2> exceptionEventProcessorAwaiter;
        readonly IMyGeotabAPIHelper myGeotabAPIHelper;
        readonly IGenericGeotabObjectCacher<Rule> ruleGeotabObjectCacher;

        // For each Rule that was looked up via the MyGeotab API because the Rule cache didn't know it: whether it is a ZoneStop Rule.
        readonly ConcurrentDictionary<Id, bool> lookedUpRuleIsZoneStopRule = new();
        // For each Rule whose most recent look-up failed: when it failed.
        readonly ConcurrentDictionary<Id, DateTime> ruleLookUpFailureTimesUtc = new();
        bool ruleCacheWaitCompleted = false;

        readonly Logger logger = LogManager.GetCurrentClassLogger();

        /// <inheritdoc/>
        public string Id { get; private set; }

        /// <summary>
        /// The longest time to wait, once per process, for the <see cref="Rule"/> cache to complete its first update. Until it has, it knows no <see cref="Rule"/>s, and every <see cref="Rule"/> would have to be looked up via the MyGeotab API instead. Time during which ExceptionEventProcessor2 counts as paused for database maintenance doesn't count towards it: the service that updates the cache, RuleProcessor2, is paused for maintenance too, and updates the cache once maintenance ends.
        /// </summary>
        internal TimeSpan RuleCacheWaitLimit { get; set; } = TimeSpan.FromMinutes(10);

        /// <summary>
        /// The interval at which the <see cref="Rule"/> cache is checked while waiting for it to complete its first update.
        /// </summary>
        internal TimeSpan RuleCacheWaitPollInterval { get; set; } = TimeSpan.FromSeconds(1);

        /// <summary>
        /// How long to wait, after a <see cref="Rule"/>'s look-up via the MyGeotab API fails, before looking it up again. Until then, its <see cref="ExceptionEvent"/>s are kept, and the <see cref="Rule"/>s of other <see cref="ExceptionEvent"/>s are still looked up.
        /// </summary>
        internal TimeSpan LookUpRetryInterval { get; set; } = TimeSpan.FromMinutes(10);

        /// <summary>
        /// Initializes a new instance of the <see cref="GeotabZoneStopFilterer"/> class.
        /// </summary>
        /// <param name="adapterConfiguration">The adapter's configuration.</param>
        /// <param name="exceptionEventProcessorAwaiter">The awaiter of ExceptionEventProcessor2, the service on whose behalf the filter runs, through which the wait for the <see cref="Rule"/> cache and each look-up of a <see cref="Rule"/> via the MyGeotab API count that service as paused for database maintenance.</param>
        /// <param name="ruleGeotabObjectCacher">The <see cref="Rule"/> cache.</param>
        /// <param name="myGeotabAPIHelper">The MyGeotab API helper, for looking up <see cref="Rule"/>s that the cache doesn't know.</param>
        public GeotabZoneStopFilterer(IAdapterConfiguration adapterConfiguration, IBackgroundServiceAwaiter<ExceptionEventProcessor2> exceptionEventProcessorAwaiter, IGenericGeotabObjectCacher<Rule> ruleGeotabObjectCacher, IMyGeotabAPIHelper myGeotabAPIHelper)
        {
            this.adapterConfiguration = adapterConfiguration;
            this.exceptionEventProcessorAwaiter = exceptionEventProcessorAwaiter;
            this.ruleGeotabObjectCacher = ruleGeotabObjectCacher;
            this.myGeotabAPIHelper = myGeotabAPIHelper;

            Id = Guid.NewGuid().ToString();
            logger.Debug($"{nameof(GeotabZoneStopFilterer)} [Id: {Id}] created.");
        }

        /// <inheritdoc/>
        public async Task<List<ExceptionEvent>> ApplyZoneStopFilterAsync(List<ExceptionEvent> exceptionEventsToBeFiltered, CancellationToken cancellationToken)
        {
            if (adapterConfiguration.TrackZoneStops == true)
            {
                // ZoneStops are being tracked. All ExceptionEvents should be kept.
                return exceptionEventsToBeFiltered;
            }

            await WaitForRuleCacheIfNeededAsync(cancellationToken);

            // Collect the Ids of any Rules that are not known yet, each once, except those whose last look-up failed too recently to try again.
            var unknownRuleIds = new List<Id>();
            var unknownRuleIdSet = new HashSet<Id>();
            foreach (var exceptionEvent in exceptionEventsToBeFiltered)
            {
                var ruleId = GetClassifiableRuleId(exceptionEvent);
                if (ruleId != null && IsKnownRule(ruleId) == false && IsLookUpRetryDue(ruleId) == true && unknownRuleIdSet.Add(ruleId))
                {
                    unknownRuleIds.Add(ruleId);
                }
            }

            // Look up the unknown Rules, remembering each result. If a look-up fails (whether because of a MyGeotab connectivity issue or something specific to the Rule), the remaining look-ups in this batch are skipped, the ExceptionEvents of that Rule and of any Rules not yet looked up are kept, and that Rule is not looked up again until the LookUpRetryInterval has passed, so that it can't hold up the look-ups of other Rules in later batches.
            // Each look-up runs through ExceptionEventProcessor2's awaiter: while it goes on (the MyGeotab API helper retrying a call that times out or that MyGeotab answers with a 503, say), the service counts as paused for database maintenance, and if it did, it stays paused until maintenance ends. It stays paused after a look-up that fails too, since a failure is handled here and the processor writes the batch as soon as the filter returns.
            var rulesLookedUp = 0;
            foreach (var ruleId in unknownRuleIds)
            {
                try
                {
                    // The caller's token ends the look-up's retries, and the waits between them, at a stop. The ExceptionEvent processor passes its host stopping token, which the host cancels before it waits for that service to stop, and which the processor checks before it writes the batch.
                    var rules = await exceptionEventProcessorAwaiter.WaitForMyGeotabCallAsync(() => myGeotabAPIHelper.GetAsync<Rule>(new RuleSearch { Id = ruleId }, adapterConfiguration.TimeoutSecondsForMyGeotabTasks, cancellationToken), cancellationToken, holdAfterFailure: true);
                    lookedUpRuleIsZoneStopRule[ruleId] = rules.Any(rule => ruleId.Equals(rule.Id) && rule.BaseType == ExceptionRuleBaseType.ZoneStop);
                    ruleLookUpFailureTimesUtc.TryRemove(ruleId, out _);
                    rulesLookedUp++;
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    ruleLookUpFailureTimesUtc[ruleId] = DateTime.UtcNow;
                    logger.Warn(exception, $"{CurrentClassName} could not look up {nameof(Rule)} '{ruleId}' via the MyGeotab API to find out whether it is a ZoneStop {nameof(Rule)} ({exception.GetType().Name}: {exception.Message}). Its {nameof(ExceptionEvent)}s will be persisted, even if it is a ZoneStop {nameof(Rule)}, until it is looked up again, with the first batch that contains them once {LookUpRetryInterval} has passed. The {nameof(ExceptionEvent)}s of the {unknownRuleIds.Count - rulesLookedUp - 1} other {nameof(Rule)}(s) not yet looked up in this batch will also be persisted; each of those {nameof(Rule)}s will be looked up with the next batch that contains its {nameof(ExceptionEvent)}s.");
                    break;
                }
            }

            var filteredExceptionEvents = exceptionEventsToBeFiltered.Where(exceptionEvent => IsZoneStopExceptionEvent(exceptionEvent) == false).ToList();
            if (exceptionEventsToBeFiltered.Count > 0)
            {
                logger.Debug($"{CurrentClassName} filtered-out {exceptionEventsToBeFiltered.Count - filteredExceptionEvents.Count} of {exceptionEventsToBeFiltered.Count} {nameof(ExceptionEvent)}(s) as {nameof(ExceptionEvent)}s of ZoneStop {nameof(Rule)}s; {rulesLookedUp} {nameof(Rule)}(s) looked up via the MyGeotab API.");
            }
            return filteredExceptionEvents;
        }

        /// <summary>
        /// Returns the Id of the <paramref name="exceptionEvent"/>'s <see cref="Rule"/>, or <c>null</c> if it has no <see cref="Rule"/> that could be a <see cref="ExceptionRuleBaseType.ZoneStop"/> <see cref="Rule"/> (no <see cref="Rule"/>, a <see cref="NoRule"/> or a <see cref="Rule"/> without an Id). Such <see cref="ExceptionEvent"/>s are always kept.
        /// </summary>
        static Id GetClassifiableRuleId(ExceptionEvent exceptionEvent)
        {
            var rule = exceptionEvent.Rule;
            if (rule == null || rule.GetType() == typeof(NoRule))
            {
                return null;
            }
            return rule.Id;
        }

        /// <summary>
        /// Indicates whether the type of the <see cref="Rule"/> with the <paramref name="ruleId"/> is known: the <see cref="Rule"/> cache left it out as a <see cref="ExceptionRuleBaseType.ZoneStop"/> <see cref="Rule"/> or contains it, or it was looked up.
        /// </summary>
        bool IsKnownRule(Id ruleId)
        {
            return ruleGeotabObjectCacher.IsExcludedFromCache(ruleId) || ruleGeotabObjectCacher.GeotabObjectCache.ContainsKey(ruleId) || lookedUpRuleIsZoneStopRule.ContainsKey(ruleId);
        }

        /// <summary>
        /// Indicates whether the <see cref="Rule"/> with the <paramref name="ruleId"/> may be looked up: its last look-up, if any, didn't fail, or failed at least <see cref="LookUpRetryInterval"/> ago.
        /// </summary>
        bool IsLookUpRetryDue(Id ruleId)
        {
            return ruleLookUpFailureTimesUtc.TryGetValue(ruleId, out var lookUpFailureTimeUtc) == false || DateTime.UtcNow - lookUpFailureTimeUtc >= LookUpRetryInterval;
        }

        /// <summary>
        /// Indicates whether the <paramref name="exceptionEvent"/>'s <see cref="Rule"/> is known to be a <see cref="ExceptionRuleBaseType.ZoneStop"/> <see cref="Rule"/>. The <see cref="Rule"/> cache is consulted before the results of earlier look-ups, so that what the cache has learned about a <see cref="Rule"/> since then prevails.
        /// </summary>
        bool IsZoneStopExceptionEvent(ExceptionEvent exceptionEvent)
        {
            var ruleId = GetClassifiableRuleId(exceptionEvent);
            if (ruleId == null)
            {
                return false;
            }
            if (ruleGeotabObjectCacher.IsExcludedFromCache(ruleId))
            {
                return true;
            }
            if (ruleGeotabObjectCacher.GeotabObjectCache.ContainsKey(ruleId))
            {
                // ZoneStop Rules are kept out of the cache, so a cached Rule is not one.
                return false;
            }
            return lookedUpRuleIsZoneStopRule.TryGetValue(ruleId, out var isZoneStopRule) && isZoneStopRule;
        }

        /// <summary>
        /// Once per process: if the <see cref="Rule"/> cache is enabled but has not completed its first update yet (e.g. because the <see cref="ExceptionEvent"/> feed started before the service that updates the cache), waits until it has, for at most <see cref="RuleCacheWaitLimit"/>, not counting any time during which ExceptionEventProcessor2 counts as paused for database maintenance.
        /// </summary>
        /// <remarks>
        /// ExceptionEventProcessor2 writes nothing to the adapter database during the wait, and writes the batch being filtered as soon as the filter returns, so the wait runs through its awaiter's <see cref="IBackgroundServiceAwaiter{T}.WaitAsPausedDuringDatabaseMaintenanceAsync"/>: the service counts as paused while maintenance is in progress during the wait, and, if it did, is held until maintenance ends. Otherwise maintenance, which pauses RuleProcessor2 too and so keeps the cache from being populated, would wait out its own limit for this service, and skip its work.
        /// </remarks>
        async Task WaitForRuleCacheIfNeededAsync(CancellationToken cancellationToken)
        {
            if (ruleCacheWaitCompleted == true)
            {
                return;
            }

            if (adapterConfiguration.EnableRuleCache == true && ruleGeotabObjectCacher.LastUpdatedTimeUTC == default)
            {
                logger.Info($"{CurrentClassName} is waiting up to {RuleCacheWaitLimit}, not counting any time paused for database maintenance, for the {nameof(Rule)} cache to be populated, so that it can identify {nameof(ExceptionEvent)}s of ZoneStop {nameof(Rule)}s without looking up each {nameof(Rule)} via the MyGeotab API.");
                await exceptionEventProcessorAwaiter.WaitAsPausedDuringDatabaseMaintenanceAsync(() => PollRuleCacheAsync(cancellationToken), RuleCacheWaitDescription, cancellationToken);
            }
            ruleCacheWaitCompleted = true;
        }

        /// <summary>
        /// Checks the <see cref="Rule"/> cache every <see cref="RuleCacheWaitPollInterval"/> until it has completed its first update, or until it has waited <see cref="RuleCacheWaitLimit"/>, not counting the time during which ExceptionEventProcessor2 counts as paused for database maintenance.
        /// </summary>
        async Task PollRuleCacheAsync(CancellationToken cancellationToken)
        {
            // Runs only while the service doesn't count as paused for database maintenance.
            var timeWaitedTowardsLimit = new Stopwatch();
            while (ruleGeotabObjectCacher.LastUpdatedTimeUTC == default)
            {
                if (exceptionEventProcessorAwaiter.ServiceIsPausedForDatabaseMaintenance == true)
                {
                    timeWaitedTowardsLimit.Stop();
                }
                else
                {
                    timeWaitedTowardsLimit.Start();
                }
                if (timeWaitedTowardsLimit.Elapsed >= RuleCacheWaitLimit)
                {
                    logger.Warn($"{CurrentClassName}: the {nameof(Rule)} cache was not populated within {RuleCacheWaitLimit}, not counting any time paused for database maintenance. {nameof(Rule)}s that it doesn't know will be looked up via the MyGeotab API instead.");
                    break;
                }
                await Task.Delay(RuleCacheWaitPollInterval, cancellationToken);
            }
        }
    }
}
