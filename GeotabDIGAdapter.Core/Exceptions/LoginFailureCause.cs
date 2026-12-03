namespace MyGeotabAPIAdapter.Exceptions
{
    /// <summary>
    /// Why the last login to an API gave up. It decides only how the failure is reported and how long the next login
    /// waits: either way, the API is treated as logged out until a login succeeds.
    /// </summary>
    public enum LoginFailureCause
    {
        /// <summary>
        /// The API rejected the credentials, or forbade the login. Logging in again with the same credentials is unlikely
        /// to succeed until they are corrected, and repeated attempts risk locking the account, so the next attempts are
        /// spaced out furthest.
        /// </summary>
        CredentialsRejected,

        /// <summary>
        /// The login gave up for any other reason, such as an answer it could not read.
        /// </summary>
        Other
    }
}
