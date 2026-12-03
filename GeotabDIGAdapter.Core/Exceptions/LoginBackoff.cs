namespace MyGeotabAPIAdapter.Exceptions
{
    /// <summary>
    /// How long to wait before logging in again after a login to an API has given up. The wait starts at
    /// <see cref="InitialLoginRetryInterval"/> and doubles with each login in a row that gives up, up to a cap that
    /// depends on the cause: rejected credentials are unlikely to be accepted until someone corrects them, and repeated
    /// logins with them risk locking the account, so they wait longest.
    /// </summary>
    public static class LoginBackoff
    {
        /// <summary>
        /// The wait after the first login in a row that gives up.
        /// </summary>
        public static readonly TimeSpan InitialLoginRetryInterval = TimeSpan.FromMinutes(1);

        /// <summary>
        /// The longest wait after a login whose credentials were rejected.
        /// </summary>
        public static readonly TimeSpan MaxCredentialsRejectedRetryInterval = TimeSpan.FromMinutes(30);

        /// <summary>
        /// The longest wait after a login that gave up for any other reason.
        /// </summary>
        public static readonly TimeSpan MaxOtherLoginFailureRetryInterval = TimeSpan.FromMinutes(5);

        /// <summary>
        /// Gets how long to wait after the login failure described by <paramref name="loginFailure"/> before logging in
        /// again.
        /// </summary>
        /// <param name="loginFailure">The last login failure.</param>
        /// <returns>The wait: 1, 2, 4, 8, 16 and then 30 minutes for rejected credentials, and 1, 2, 4 and then 5 minutes otherwise.</returns>
        public static TimeSpan GetRetryInterval(LoginFailureInfo loginFailure)
        {
            ArgumentNullException.ThrowIfNull(loginFailure);

            var maxInterval = loginFailure.Cause == LoginFailureCause.CredentialsRejected
                ? MaxCredentialsRejectedRetryInterval
                : MaxOtherLoginFailureRetryInterval;

            // Doubled one failure at a time rather than raised to a power, so that a count that has grown large over a long
            // outage cannot overflow.
            var interval = InitialLoginRetryInterval;
            for (int failure = 1; failure < loginFailure.ConsecutiveFailures && interval < maxInterval; failure++)
            {
                interval += interval;
            }
            return interval < maxInterval ? interval : maxInterval;
        }

        /// <summary>
        /// Gets the earliest time, in UTC, at which to log in again after the login failure described by
        /// <paramref name="loginFailure"/>. The wait is measured from the failure, whichever caller's login it was.
        /// </summary>
        /// <param name="loginFailure">The last login failure.</param>
        /// <returns>The time of the failure plus <see cref="GetRetryInterval"/>.</returns>
        public static DateTime NextAttemptUtc(LoginFailureInfo loginFailure)
        {
            ArgumentNullException.ThrowIfNull(loginFailure);
            return loginFailure.LastFailureUtc + GetRetryInterval(loginFailure);
        }
    }
}
