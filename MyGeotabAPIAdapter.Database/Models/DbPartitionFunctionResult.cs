namespace MyGeotabAPIAdapter.Database.Models
{
    /// <summary>
    /// The result of one call of the PostgreSQL partition function, spManagePartitions: one call creates at most a batch of partitions, and reports whether more remain to be created.
    /// </summary>
    public class DbPartitionFunctionResult
    {
        /// <summary>
        /// <c>true</c> when partitions remain to be created after this call, so that the function must be called again, in a new transaction; <c>false</c> when none do.
        /// </summary>
        public bool MorePartitionsRemain { get; set; }
    }
}
