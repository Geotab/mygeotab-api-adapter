using System;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// A failure that a test simulates, such as that of a database query or write. It has its own type, so that an
    /// assertion that expects it can't be satisfied by an exception that the code under test throws for another reason.
    /// </summary>
    public sealed class SimulatedFailureException : Exception
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="SimulatedFailureException"/> class.
        /// </summary>
        /// <param name="message">What the simulated failure is.</param>
        public SimulatedFailureException(string message) : base(message)
        {
        }
    }
}
