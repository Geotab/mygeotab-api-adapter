using System;
using MyGeotabAPIAdapter.Exceptions;
using Xunit;

namespace MyGeotabAPIAdapter.Tests.GeotabDIGAdapter.Core.Exceptions
{
    /// <summary>
    /// Tests covering <see cref="LoginBackoff"/>: how long the Orchestrator waits before logging in again after a login has
    /// given up. The wait doubles from one minute with each consecutive failure, up to 30 minutes for rejected credentials
    /// and 5 minutes for any other cause, and is measured from the last failure.
    /// </summary>
    public class LoginBackoffTests
    {
        static readonly DateTime LastFailureUtc = new(2026, 11, 9, 12, 0, 0, DateTimeKind.Utc);

        [Theory]
        [InlineData(1, 1)]
        [InlineData(2, 2)]
        [InlineData(3, 4)]
        [InlineData(4, 8)]
        [InlineData(5, 16)]
        [InlineData(6, 30)]
        [InlineData(7, 30)]
        [InlineData(1000, 30)]
        [InlineData(int.MaxValue, 30)]
        public void RetryInterval_ForRejectedCredentials_DoublesFromOneMinute_UpToThirtyMinutes(int consecutiveFailures, int expectedMinutes)
        {
            var loginFailure = new LoginFailureInfo(LoginFailureCause.CredentialsRejected, consecutiveFailures, LastFailureUtc);

            Assert.Equal(TimeSpan.FromMinutes(expectedMinutes), LoginBackoff.GetRetryInterval(loginFailure));
            Assert.Equal(LastFailureUtc.AddMinutes(expectedMinutes), LoginBackoff.NextAttemptUtc(loginFailure));
        }

        [Theory]
        [InlineData(1, 1)]
        [InlineData(2, 2)]
        [InlineData(3, 4)]
        [InlineData(4, 5)]
        [InlineData(5, 5)]
        [InlineData(1000, 5)]
        [InlineData(int.MaxValue, 5)]
        public void RetryInterval_ForAnyOtherCause_DoublesFromOneMinute_UpToFiveMinutes(int consecutiveFailures, int expectedMinutes)
        {
            var loginFailure = new LoginFailureInfo(LoginFailureCause.Other, consecutiveFailures, LastFailureUtc);

            Assert.Equal(TimeSpan.FromMinutes(expectedMinutes), LoginBackoff.GetRetryInterval(loginFailure));
            Assert.Equal(LastFailureUtc.AddMinutes(expectedMinutes), LoginBackoff.NextAttemptUtc(loginFailure));
        }

        [Fact]
        public void RetryInterval_AfterACountThatStartsAgain_IsTheInitialInterval()
        {
            // A successful login clears the helper's record, so the next failure is the first again (the helper tests cover
            // the count itself): its wait is back to the initial interval, whatever the last one was.
            Assert.Equal(TimeSpan.FromMinutes(30), LoginBackoff.GetRetryInterval(new LoginFailureInfo(LoginFailureCause.CredentialsRejected, 9, LastFailureUtc)));
            Assert.Equal(LoginBackoff.InitialLoginRetryInterval, LoginBackoff.GetRetryInterval(new LoginFailureInfo(LoginFailureCause.CredentialsRejected, 1, LastFailureUtc)));
        }

        [Fact]
        public void Constants_AreThoseDecided()
        {
            Assert.Equal(TimeSpan.FromMinutes(1), LoginBackoff.InitialLoginRetryInterval);
            Assert.Equal(TimeSpan.FromMinutes(30), LoginBackoff.MaxCredentialsRejectedRetryInterval);
            Assert.Equal(TimeSpan.FromMinutes(5), LoginBackoff.MaxOtherLoginFailureRetryInterval);
        }
    }
}
