namespace MyGeotabAPIAdapter
{
    /// <summary>
    /// Interface for a class that tracks the Orchestrator service.
    /// </summary>
    public interface IOrchestratorServiceTracker
    {
        /// <summary>
        /// A unique identifier assigned during instantiation. Intended for debugging purposes.
        /// </summary>
        string Id { get; }

        /// <summary>
        /// Indicates whether the Orchestrator service has been initialized.
        /// </summary>
        bool OrchestratorServiceInitialized { get; set; }
    }
}
