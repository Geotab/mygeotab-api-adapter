namespace MyGeotabAPIAdapter.Exceptions
{
    /// <summary>
    /// The last time a login to an API gave up, and how many logins in a row have given up since one last succeeded.
    /// </summary>
    /// <param name="Cause">Why the last login gave up.</param>
    /// <param name="ConsecutiveFailures">How many logins in a row have given up, counting the last one. At least 1.</param>
    /// <param name="LastFailureUtc">When the last login gave up, in UTC.</param>
    public sealed record LoginFailureInfo(LoginFailureCause Cause, int ConsecutiveFailures, DateTime LastFailureUtc);
}
