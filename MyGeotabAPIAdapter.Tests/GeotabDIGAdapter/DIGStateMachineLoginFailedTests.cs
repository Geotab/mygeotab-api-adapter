using GeotabDIGAdapter;
using Moq;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Exceptions;
using MyGeotabAPIAdapter.Logging;
using System;
using Xunit;
// The API Adapter has a state machine and state enums with the same names, and the enclosing namespace wins over a using
// directive.
using DIGState = GeotabDIGAdapter.State;
using DIGStateMachine = GeotabDIGAdapter.StateMachine<MyGeotabAPIAdapter.Database.Models.DbGdaMiddlewareVersionInfo>;
using DIGStateReason = GeotabDIGAdapter.StateReason;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Tests covering how the Geotab DIG Adapter's state machine maps the login-failed exceptions. They are subtypes of the
    /// connection exceptions, so they must be told apart first: a login that has given up puts its API into the
    /// login-failed state, which the Orchestrator leaves only at the pace of the login back-off, not into the "not
    /// available" state, which it tries to restore every few seconds.
    /// </summary>
    public class DIGStateMachineLoginFailedTests
    {
        static DIGStateMachine CreateStateMachine()
        {
            var stateMachine = new DIGStateMachine(Mock.Of<IDIGAdapterConfiguration>(), Array.Empty<ServiceOptions>());
            stateMachine.SetStateReason(DIGStateReason.ApplicationNotInitialized, false);
            return stateMachine;
        }

        public enum ThrownException
        {
            DIGLoginFailedCredentialsRejected,
            DIGLoginFailedOther,
            MyAdminLoginFailedCredentialsRejected,
            MyAdminLoginFailedOther,
            DIGConnection,
            MyAdminConnection,
        }

        static Exception Create(ThrownException thrownException) => thrownException switch
        {
            ThrownException.DIGLoginFailedCredentialsRejected => new DIGLoginFailedException(LoginFailureCause.CredentialsRejected),
            ThrownException.DIGLoginFailedOther => new DIGLoginFailedException(LoginFailureCause.Other, new Exception("inner")),
            ThrownException.MyAdminLoginFailedCredentialsRejected => new MyAdminLoginFailedException(LoginFailureCause.CredentialsRejected),
            ThrownException.MyAdminLoginFailedOther => new MyAdminLoginFailedException(LoginFailureCause.Other, new Exception("inner")),
            ThrownException.DIGConnection => new DIGConnectionException("outage"),
            ThrownException.MyAdminConnection => new MyAdminConnectionException("outage"),
            _ => throw new ArgumentOutOfRangeException(nameof(thrownException)),
        };

        [Theory]
        [InlineData(ThrownException.DIGLoginFailedCredentialsRejected, DIGStateReason.DIGLoginFailed)]
        [InlineData(ThrownException.DIGLoginFailedOther, DIGStateReason.DIGLoginFailed)]
        [InlineData(ThrownException.MyAdminLoginFailedCredentialsRejected, DIGStateReason.MyAdminLoginFailed)]
        [InlineData(ThrownException.MyAdminLoginFailedOther, DIGStateReason.MyAdminLoginFailed)]
        [InlineData(ThrownException.DIGConnection, DIGStateReason.DIGNotAvailable)]
        [InlineData(ThrownException.MyAdminConnection, DIGStateReason.MyAdminNotAvailable)]
        public void HandleException_SetsTheStateReasonForTheExceptionsType_AndNoOther(ThrownException thrownException, DIGStateReason expectedStateReason)
        {
            var stateMachine = CreateStateMachine();

            stateMachine.HandleException(Create(thrownException), NLogLogLevelName.Error);

            Assert.Equal([expectedStateReason], stateMachine.GetActiveStateReasons());
            Assert.Equal(DIGState.Waiting, stateMachine.CurrentState);
        }
    }
}
