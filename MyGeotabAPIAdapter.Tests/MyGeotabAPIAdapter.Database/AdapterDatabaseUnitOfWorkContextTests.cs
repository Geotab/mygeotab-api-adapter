using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// How <see cref="AdapterDatabaseUnitOfWorkContext.CreateUnitOfWork(Databases)"/> treats a context whose previous
    /// <see cref="UnitOfWork"/> is still open: it waits up to 2 seconds for that unit of work to be disposed, then throws.
    /// The context opens fake connections, so no database is needed.
    /// </summary>
    public class AdapterDatabaseUnitOfWorkContextTests
    {
        // CreateUnitOfWork is synchronous, so each test calls it on a thread of its own and waits at most this long for it,
        // so that a wait that never ends fails the test instead of hanging the run.
        static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(10);

        sealed class TestConnectionInfoContainer(ConnectionInfo adapterDatabaseConnectionInfo) : IAdapterDatabaseConnectionInfoContainer
        {
            public ConnectionInfo AdapterDatabaseConnectionInfo { get; } = adapterDatabaseConnectionInfo;
        }

        static AdapterDatabaseUnitOfWorkContext CreateContext()
        {
            var calls = new List<string>();
            var connectionInfo = new ConnectionInfo("Host=unused", "PostgreSQL", Databases.AdapterDatabase, 30);
            return new AdapterDatabaseUnitOfWorkContext(new TestConnectionInfoContainer(connectionInfo), () => new FakeDbConnection("base", calls));
        }

        [Fact]
        public async Task WhileAUnitOfWorkIsOpen_CreatingAnother_ThrowsAfterAboutTwoSeconds()
        {
            var context = CreateContext();
            var openUnitOfWork = context.CreateUnitOfWork(Databases.AdapterDatabase);
            var stopwatch = Stopwatch.StartNew();
            // From another thread: the open unit of work belongs to the context, whichever thread asks.
            var creating = Task.Run(() => context.CreateUnitOfWork(Databases.AdapterDatabase));

            try
            {
                var finished = await Task.WhenAny(creating, Task.Delay(LongestWait, TestContext.Current.CancellationToken));

                Assert.True(finished == creating, $"CreateUnitOfWork had neither returned nor thrown {LongestWait.TotalSeconds} seconds after it was called, while the unit of work it was waiting for stayed open.");
                var exception = Assert.IsType<InvalidOperationException>(creating.Exception?.InnerException);
                Assert.Contains($"Cannot create a new {nameof(UnitOfWork)}", exception.Message);
                Assert.True(stopwatch.Elapsed >= TimeSpan.FromSeconds(1.9), $"CreateUnitOfWork threw after {stopwatch.Elapsed.TotalSeconds:F2} seconds, without waiting for the open unit of work.");
            }
            finally
            {
                // Lets a call that is still waiting finish, so that its thread is released, and disposes what it created.
                openUnitOfWork.Dispose();
                try
                {
                    (await creating).Dispose();
                }
                catch (Exception)
                {
                    // The call threw, so there is nothing to dispose; the assertions above report how it failed.
                }
            }
        }

        [Fact]
        public async Task AUnitOfWorkDisposedDuringTheWait_LetsTheNextOneBeCreated()
        {
            var context = CreateContext();
            var openUnitOfWork = context.CreateUnitOfWork(Databases.AdapterDatabase);
            var creating = Task.Run(() => context.CreateUnitOfWork(Databases.AdapterDatabase));
            UnitOfWork nextUnitOfWork = null;

            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(300), TestContext.Current.CancellationToken);
                openUnitOfWork.Dispose();
                var finished = await Task.WhenAny(creating, Task.Delay(LongestWait, TestContext.Current.CancellationToken));

                Assert.True(finished == creating, $"CreateUnitOfWork had neither returned nor thrown {LongestWait.TotalSeconds} seconds after it was called.");
                nextUnitOfWork = await creating;
                Assert.False(nextUnitOfWork.IsDisposed);
                Assert.Equal(nextUnitOfWork.Id, context.GetUnitOfWorkId());
            }
            finally
            {
                if (!openUnitOfWork.IsDisposed)
                {
                    openUnitOfWork.Dispose();
                }
                nextUnitOfWork?.Dispose();
            }
        }
    }
}
