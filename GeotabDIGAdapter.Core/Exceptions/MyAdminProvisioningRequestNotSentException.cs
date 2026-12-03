namespace MyGeotabAPIAdapter.Exceptions
{
    /// <summary>
    /// A custom <see cref="Exception"/> to be raised when a MyAdmin provisioning request for a device was not sent because the caller's step before sending it failed (see <see cref="MyGeotabAPIAdapter.MyAdminAPI.ProvisioningSendHooks.BeforeSendAsync"/>): for the DIG Adapter, the adapter database could not record that the request was about to be sent, or the device's queue record was no longer held by the claim that took it. Nothing was sent by that attempt, and every earlier attempt of the same call was rejected by MyAdmin before processing it, so MyAdmin did not provision the device. The inner exception is the failure of that step. It is never retried, and never returned as a failure result: the device was not rejected, and is not recorded as possibly provisioned.
    /// </summary>
    public class MyAdminProvisioningRequestNotSentException : Exception
    {
        /// <summary>
        /// Creates a new <see cref="MyAdminProvisioningRequestNotSentException"/>.
        /// </summary>
        /// <param name="thirdPartyId">The ThirdPartyId of the device whose provisioning request was not sent.</param>
        /// <param name="inner">The failure of the step before sending the request.</param>
        public MyAdminProvisioningRequestNotSentException(string thirdPartyId, Exception inner)
            : base($"The provisioning request for the device with ThirdPartyId '{thirdPartyId}' was not sent, because the step before sending it failed: {inner.Message}", inner)
        {
            ThirdPartyId = thirdPartyId;
        }

        /// <summary>
        /// The ThirdPartyId of the device whose provisioning request was not sent.
        /// </summary>
        public string ThirdPartyId { get; }
    }
}
