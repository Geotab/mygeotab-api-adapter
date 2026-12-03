using MyGeotabAPIAdapter.Exceptions;

namespace MyGeotabAPIAdapter.MyAdminAPI
{
    /// <summary>
    /// Represents the result of a call to the MyAdmin API <see href="https://developers.geotab.com/myAdmin/apiReference/methods/ProvisionDevice/index.html">ProvisionDevice</see> method. Contains details from the returned <see href="https://developers.geotab.com/myAdmin/apiReference/objects/ProvisionResult/">ProvisionResult</see> along with additional metadata added by this middleware, if applicable.
    /// </summary>
    public class ProvisionDeviceResult
    {
        /// <summary>
        /// The words every failure reason of a device MyAdmin may already have provisioned, and billed, carries, so that one
        /// search finds them all. MyAdmin gives each device it provisions a serial number of its own, so queueing such a
        /// device again provisions, and bills, a second one.
        /// </summary>
        public const string MayHaveBeenProvisionedPhrase = "MyAdmin may already have provisioned (and billed) this device";

        /// <summary>
        /// If provisioning failed, the error message indicating the reason for failure.
        /// This may contain errors from the MyAdmin API or from middleware exceptions.
        /// </summary>
        public string ErrorMessage { get; set; }

        /// <summary>
        /// The source of the error, if any.
        /// </summary>
        public ErrorSource ErrorSource { get; set; } = ErrorSource.None;

        /// <summary>
        /// The serial number of the provisioned device. For a failure, the serial number of the device MyAdmin created
        /// before the failure, when MyAdmin gave one (see <see cref="MayHaveBeenProvisioned"/>); otherwise null or empty.
        /// </summary>
        public string GeotabSerialNumber { get; set; }

        /// <summary>
        /// Indicates whether the provisioning was successful.
        /// </summary>
        public bool IsSuccess { get; set; }

        /// <summary>
        /// Indicates that the provisioning failed in a way that leaves open whether MyAdmin provisioned, and billed, the
        /// device: no answer came back after the request may have reached MyAdmin (a timeout, a lost connection or an HTTP
        /// error from the infrastructure in front of MyAdmin), or MyAdmin answered with an error that isn't its verdict on the
        /// request, or with a failed result. MyAdmin creates the device before it provisions it and doesn't remove it when a
        /// later step fails. Such a provisioning must never be sent again automatically: <see cref="ErrorMessage"/>, which
        /// carries <see cref="MayHaveBeenProvisionedPhrase"/>, says what to check in MyAdmin first. Always <c>false</c> when
        /// <see cref="IsSuccess"/> is <c>true</c>.
        /// </summary>
        public bool MayHaveBeenProvisioned { get; set; }
    }
}