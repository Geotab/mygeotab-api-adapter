using MyGeotabAPIAdapter.MyAdminAPI;

namespace MyGeotabAPIAdapter.Exceptions
{
    /// <summary>
    /// A custom <see cref="Exception"/> to be raised when a MyAdmin bulk provisioning request may have reached MyAdmin but no answer came back: the request timed out, the connection was lost after the request was sent, or the infrastructure in front of MyAdmin answered with an HTTP error. MyAdmin carries a provisioning through to the end whether or not its client is still waiting, so it may have provisioned, and billed, some or all of the devices, whose serial numbers only its answer carries. The request is therefore never sent again automatically: the devices must be found in MyAdmin first.
    /// </summary>
    public class MyAdminProvisioningOutcomeUnknownException : Exception
    {
        /// <summary>
        /// Creates a new <see cref="MyAdminProvisioningOutcomeUnknownException"/>.
        /// </summary>
        /// <param name="message">The error message.</param>
        /// <param name="productId">The product ID of the devices requested.</param>
        /// <param name="erpNo">The ERP number of the account the devices were requested for, if one was given.</param>
        /// <param name="quantity">The number of devices in the request whose outcome is unknown.</param>
        /// <param name="requestStartedUtc">When the request was first sent (UTC).</param>
        /// <param name="requestEndedUtc">When the request ended without an answer (UTC).</param>
        /// <param name="reason">Why the request ended without an answer.</param>
        /// <param name="completedResults">The results of the earlier requests of the same call, which MyAdmin answered.</param>
        /// <param name="inner">The inner <see cref="Exception"/>.</param>
        public MyAdminProvisioningOutcomeUnknownException(string message, int productId, string? erpNo, int quantity, DateTime requestStartedUtc, DateTime requestEndedUtc, string reason, IReadOnlyList<ProvisionDeviceResult> completedResults, Exception inner)
            : base(message, inner)
        {
            ProductId = productId;
            ErpNo = erpNo;
            Quantity = quantity;
            RequestStartedUtc = requestStartedUtc;
            RequestEndedUtc = requestEndedUtc;
            Reason = reason;
            CompletedResults = completedResults;
        }

        /// <summary>
        /// The results of the earlier requests of the same call, which MyAdmin answered. Their serial numbers are provisioned and must be recorded.
        /// </summary>
        public IReadOnlyList<ProvisionDeviceResult> CompletedResults { get; }

        /// <summary>
        /// The ERP number of the account the devices were requested for, if one was given.
        /// </summary>
        public string? ErpNo { get; }

        /// <summary>
        /// The product ID of the devices requested.
        /// </summary>
        public int ProductId { get; }

        /// <summary>
        /// The number of devices in the request whose outcome is unknown.
        /// </summary>
        public int Quantity { get; }

        /// <summary>
        /// Why the request ended without an answer.
        /// </summary>
        public string Reason { get; }

        /// <summary>
        /// When the request ended without an answer (UTC). MyAdmin may still have been provisioning after this time.
        /// </summary>
        public DateTime RequestEndedUtc { get; }

        /// <summary>
        /// When the request was first sent (UTC). Devices MyAdmin provisioned for it were provisioned after this time.
        /// </summary>
        public DateTime RequestStartedUtc { get; }
    }
}
