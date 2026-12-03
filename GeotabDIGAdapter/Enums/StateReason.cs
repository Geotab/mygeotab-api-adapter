namespace GeotabDIGAdapter
{
    /// <summary>
    /// A list of possible reasons for the current <see cref="State"/> of the <see cref="IStateMachine"/>.
    /// <para>
    /// <see cref="DIGLoginFailed"/> and <see cref="MyAdminLoginFailed"/> mean that the last login to that API gave up (for
    /// example, its credentials were rejected). The services that use the API skip their work while it is active, and the
    /// Orchestrator logs in again at the pace of the login back-off, clearing it when a login succeeds.
    /// </para>
    /// </summary>
    public enum StateReason { ApplicationNotInitialized, AdapterDatabaseMaintenance, AdapterDatabaseNotAvailable, DIGNotAvailable, MyAdminNotAvailable, MyGeotabNotAvailable, NoReason, DIGLoginFailed, MyAdminLoginFailed }
}
