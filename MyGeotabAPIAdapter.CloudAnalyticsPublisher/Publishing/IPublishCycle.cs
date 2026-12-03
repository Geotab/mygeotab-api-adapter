namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing
{
    /// <summary>
    /// How a publish cycle ended.
    /// </summary>
    public enum CycleOutcome
    {
        /// <summary>There was nothing to publish.</summary>
        NothingToDo,

        /// <summary>The cycle published what it found.</summary>
        Published,

        /// <summary>The cycle stopped at its cap with work left, so the next one starts at once.</summary>
        StoppedAtCap,

        /// <summary>A service started on a second copy while the cycle was built, so nothing was recorded, and the next
        /// cycle, which starts at once, builds again holding that service's tables.</summary>
        Rebuild
    }

    /// <summary>
    /// Interface for one publish cycle: it gathers work, writes it out and commits it.
    /// </summary>
    public interface IPublishCycle
    {
        /// <summary>
        /// Runs one cycle.
        /// </summary>
        /// <param name="cancellationToken">Cancelled when the publisher stops.</param>
        Task<CycleOutcome> RunAsync(CancellationToken cancellationToken);
    }
}
