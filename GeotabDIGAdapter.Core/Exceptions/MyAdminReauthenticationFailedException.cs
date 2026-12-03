namespace MyGeotabAPIAdapter.Exceptions
{
    /// <summary>
    /// A custom <see cref="Exception"/> to be raised when MyAdmin answered a request that its session had expired, and the attempt to renew the session then failed other than by the login giving up, which is a <see cref="MyAdminLoginFailedException"/>. MyAdmin checks the session before it carries out a request, so the request that found the session expired was not carried out.
    /// </summary>
    public class MyAdminReauthenticationFailedException : Exception
    {
        /// <summary>
        /// Creates a new <see cref="MyAdminReauthenticationFailedException"/>.
        /// </summary>
        /// <param name="message">The error message.</param>
        /// <param name="inner">The inner <see cref="Exception"/>: the failure of the login.</param>
        public MyAdminReauthenticationFailedException(string message, Exception inner)
            : base(message, inner)
        {
        }
    }
}
