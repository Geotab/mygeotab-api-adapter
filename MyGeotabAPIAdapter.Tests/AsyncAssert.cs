using System;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Assertions for asynchronous operations.
    /// </summary>
    public static class AsyncAssert
    {
        /// <summary>
        /// Starts <paramref name="operation"/> and asserts that it completes within <paramref name="timeout"/>, then awaits
        /// it so that any exception it threw fails the test. An operation that never completes, such as one waiting for a
        /// flag that nothing will clear, fails the assertion instead of hanging the test.
        /// </summary>
        /// <param name="operation">The operation that must complete.</param>
        /// <param name="timeout">How long to wait for <paramref name="operation"/>.</param>
        /// <param name="description">What <paramref name="operation"/> does, for the failure message.</param>
        /// <param name="cancellationToken">The test's cancellation token.</param>
        public static async Task CompletesWithinAsync(Func<Task> operation, TimeSpan timeout, string description, CancellationToken cancellationToken)
        {
            var operationTask = operation();
            var completedTask = await Task.WhenAny(operationTask, Task.Delay(timeout, cancellationToken));
            Assert.True(completedTask == operationTask, $"{description} did not complete within {timeout.TotalSeconds:0.#} seconds.");
            await operationTask;
        }
    }
}
