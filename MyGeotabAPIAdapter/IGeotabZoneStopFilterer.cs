using Geotab.Checkmate.ObjectModel.Exceptions;
using MyGeotabAPIAdapter.Configuration;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace MyGeotabAPIAdapter
{
    /// <summary>
    /// Interface for a class that is used to filter-out <see cref="ExceptionEvent"/>s of <see cref="ExceptionRuleBaseType.ZoneStop"/> <see cref="Rule"/>s when <see cref="AdapterConfiguration.TrackZoneStops"/> is <c>false</c>.
    /// </summary>
    internal interface IGeotabZoneStopFilterer
    {
        /// <summary>
        /// A unique identifier assigned during instantiation. Intended for debugging purposes.
        /// </summary>
        string Id { get; }

        /// <summary>
        /// If <see cref="AdapterConfiguration.TrackZoneStops"/> is <c>false</c>, filters-out any <see cref="ExceptionEvent"/>s in <paramref name="exceptionEventsToBeFiltered"/> whose <see cref="ExceptionEvent.Rule"/> is known to be a <see cref="ExceptionRuleBaseType.ZoneStop"/> <see cref="Rule"/> and returns the filtered list. Otherwise, returns <paramref name="exceptionEventsToBeFiltered"/> unchanged. A <see cref="Rule"/> is known to be a <see cref="ExceptionRuleBaseType.ZoneStop"/> <see cref="Rule"/> if the <see cref="Rule"/> cache left it out for that reason or, for a <see cref="Rule"/> that the cache doesn't know, if a look-up via the MyGeotab API returns it as one. <see cref="ExceptionEvent"/>s whose <see cref="Rule"/> can't be classified are kept.
        /// </summary>
        /// <param name="exceptionEventsToBeFiltered">The list of <see cref="ExceptionEvent"/>s to be filtered.</param>
        /// <remarks>
        /// Called by the ExceptionEvent processor, which writes the filtered list to the adapter database as soon as this method returns. If this method waits for the <see cref="Rule"/> cache's first update, or looks up a <see cref="Rule"/> via the MyGeotab API, that service counts as paused for database maintenance while maintenance is in progress during the wait or the look-up, and if it did, this method returns only once maintenance ends, also after a look-up that fails. So the caller must not run this method inside a wait of its own that can count the service as paused.
        /// </remarks>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>, which ends the wait for the <see cref="Rule"/> cache and a <see cref="Rule"/> look-up via the MyGeotab API, with its retries and the waits between them.</param>
        /// <returns></returns>
        Task<List<ExceptionEvent>> ApplyZoneStopFilterAsync(List<ExceptionEvent> exceptionEventsToBeFiltered, CancellationToken cancellationToken);
    }
}
