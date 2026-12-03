namespace MyGeotabAPIAdapter.Exceptions
{
    /// <summary>
    /// A <see cref="MyAdminConnectionException"/> raised when a login to the MyAdmin API has given up, and by every MyAdmin
    /// API call made while the helper waits for the next login. A call that raises it has not been rejected: the device it
    /// was for stays queued, to be handled once a login succeeds.
    /// </summary>
    /// <remarks>
    /// The message is fixed, and carries no text from the MyAdmin API. The resilience policies are matched on message text,
    /// so upstream text could otherwise steer this exception into a retry; they exclude this type by name as well. The
    /// failure itself is the <see cref="Exception.InnerException"/>, when there is one.
    /// </remarks>
    public class MyAdminLoginFailedException : MyAdminConnectionException
    {
        /// <summary>
        /// Creates a new <see cref="MyAdminLoginFailedException"/>.
        /// </summary>
        /// <param name="cause">Why the last login gave up.</param>
        public MyAdminLoginFailedException(LoginFailureCause cause)
            : base(BuildMessage(cause))
        {
            Cause = cause;
        }

        /// <summary>
        /// Creates a new <see cref="MyAdminLoginFailedException"/>.
        /// </summary>
        /// <param name="cause">Why the last login gave up.</param>
        /// <param name="inner">The failure that made the login give up.</param>
        public MyAdminLoginFailedException(LoginFailureCause cause, Exception inner)
            : base(BuildMessage(cause), inner)
        {
            Cause = cause;
        }

        /// <summary>
        /// Why the last login gave up.
        /// </summary>
        public LoginFailureCause Cause { get; }

        static string BuildMessage(LoginFailureCause cause) =>
            $"The last MyAdmin API login failed ({(cause == LoginFailureCause.CredentialsRejected ? "credentials rejected" : "login failed")}); waiting for the next login attempt.";
    }
}
