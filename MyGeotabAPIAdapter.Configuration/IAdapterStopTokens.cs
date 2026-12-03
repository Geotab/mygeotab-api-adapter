using System.Threading;

namespace MyGeotabAPIAdapter
{
    /// <summary>
    /// Interface for the stop signals that every service of an adapter shares. The host stops its hosted services one at a time, so a service's own stopping token is cancelled only when the host reaches that service; these tokens are cancelled for every service at once, as soon as the adapter begins to stop, so that no service is still waiting out a retry while the others stop.
    /// </summary>
    public interface IAdapterStopTokens
    {
        /// <summary>
        /// Cancelled once, when the adapter begins to stop. Ends every wait between retries and every further attempt given it: of database transactions, including the reloads of the shared database object caches; in the MyGeotab API Adapter of MyGeotab calls too; and in the Geotab DIG Adapter of DIG and MyAdmin calls.
        /// </summary>
        CancellationToken Stopping { get; }

        /// <summary>
        /// Cancelled a grace period after <see cref="Stopping"/>. Used only where stopping at once would lose track of work another system has already done. In the Geotab DIG Adapter, that is a DIG post or a MyAdmin provisioning request already on the wire, and the database write that records the result of one that returned. In the MyGeotab API Adapter, it is only the database write that records a DVIR update that MyGeotab accepted. Those get until this token is cancelled to finish.
        /// </summary>
        CancellationToken Grace { get; }
    }
}
