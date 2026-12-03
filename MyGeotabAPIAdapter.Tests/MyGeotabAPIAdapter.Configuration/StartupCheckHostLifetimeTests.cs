using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// When the startup check runs, relative to the host's lifetime and its hosted services, which lifetime it wraps, and who disposes that lifetime. Each test builds a real host whose lifetime records when it has started, as a Windows service's lifetime does once the Service Control Manager has handed the process its start request.
    /// </summary>
    public class StartupCheckHostLifetimeTests
    {
        const string LifetimeStarted = "lifetime started";
        const string LifetimeStopped = "lifetime stopped";
        const string LifetimeDisposed = "lifetime disposed";
        const string Checked = "checked";
        const string ServiceCreated = "service created";
        const string ServiceStarted = "service started";
        const string ApplicationStopping = "application stopping";
        const string OtherLifetimeCreated = "other lifetime created";
        static readonly TimeSpan HostTimeout = TimeSpan.FromSeconds(30);

        /// <summary>
        /// What happened, in order.
        /// </summary>
        sealed class EventLog
        {
            readonly ConcurrentQueue<string> events = new();
            public void Add(string name) => events.Enqueue(name);
            public string[] Events => events.ToArray();
        }

        /// <summary>
        /// A host lifetime that records its start, stop and disposal.
        /// </summary>
        sealed class RecordingHostLifetime(EventLog eventLog) : IHostLifetime, IDisposable
        {
            public Task WaitForStartAsync(CancellationToken cancellationToken)
            {
                eventLog.Add(LifetimeStarted);
                return Task.CompletedTask;
            }

            public Task StopAsync(CancellationToken cancellationToken)
            {
                eventLog.Add(LifetimeStopped);
                return Task.CompletedTask;
            }

            public void Dispose() => eventLog.Add(LifetimeDisposed);
        }

        /// <summary>
        /// A host lifetime whose start completes only when the test opens its gate, as a Windows service's completes only when the Service Control Manager hands the process its start request.
        /// </summary>
        sealed class GatedHostLifetime(EventLog eventLog) : IHostLifetime
        {
            readonly TaskCompletionSource called = new(TaskCreationOptions.RunContinuationsAsynchronously);
            readonly TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

            /// <summary>
            /// Completes when the host has called <see cref="WaitForStartAsync(CancellationToken)"/>.
            /// </summary>
#pragma warning disable VSTHRD003 // A signal for the test to await: the TaskCompletionSource runs its continuations asynchronously, so awaiting it from another context can't deadlock.
            public Task Called => called.Task;
#pragma warning restore VSTHRD003

            public void OpenGate() => gate.SetResult();

            public async Task WaitForStartAsync(CancellationToken cancellationToken)
            {
                called.SetResult();
#pragma warning disable VSTHRD003 // Avoid awaiting foreign Tasks: the gate is this lifetime's own, opened by the test.
                await gate.Task;
#pragma warning restore VSTHRD003 // Avoid awaiting foreign Tasks
                eventLog.Add(LifetimeStarted);
            }

            public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        }

        /// <summary>
        /// A lifetime that records its creation, for registrations that must not be the one wrapped or used.
        /// </summary>
        sealed class OtherHostLifetime : IHostLifetime
        {
            public OtherHostLifetime(EventLog eventLog) => eventLog.Add(OtherLifetimeCreated);

            public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

            public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        }

        /// <summary>
        /// A lifetime registered as an instance, which records whether it was disposed.
        /// </summary>
        sealed class InstanceHostLifetime : IHostLifetime, IDisposable
        {
            public bool Disposed { get; private set; }

            public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

            public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

            public void Dispose() => Disposed = true;
        }

        /// <summary>
        /// Records its creation, as a service that writes to the database in its constructor would touch the database, and its start.
        /// </summary>
        sealed class RecordingService : IHostedService
        {
            readonly EventLog eventLog;

            public RecordingService(EventLog eventLog)
            {
                this.eventLog = eventLog;
                eventLog.Add(ServiceCreated);
            }

            public Task StartAsync(CancellationToken cancellationToken)
            {
                eventLog.Add(ServiceStarted);
                return Task.CompletedTask;
            }

            public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        }

        /// <summary>
        /// Builds a host with <see cref="RecordingHostLifetime"/> as its lifetime, wrapped with <paramref name="check"/> as the adapters wrap theirs, and a <see cref="RecordingService"/>.
        /// </summary>
        static IHost BuildHost(EventLog eventLog, Action<IServiceProvider> check)
        {
            return new HostBuilder()
                .ConfigureServices(services =>
                {
                    services.AddSingleton(eventLog);
                    services.AddSingleton<IHostLifetime, RecordingHostLifetime>();
                    services.AddStartupCheck(check);
                    services.AddHostedService<RecordingService>();
                })
                .Build();
        }

        [Fact]
        public void ALifetimeRegisteredBetweenTwoChecks_MakesTheGuardThrow()
        {
            var eventLog = new EventLog();
            using var host = new HostBuilder()
                .ConfigureServices(services =>
                {
                    services.AddSingleton(eventLog);
                    services.AddSingleton<IHostLifetime, RecordingHostLifetime>();
                    services.AddStartupCheck(serviceProvider => serviceProvider.GetRequiredService<EventLog>().Add(Checked + " 1"));
                    services.AddSingleton<IHostLifetime, ConsoleLifetime>();
                    services.AddStartupCheck(serviceProvider => serviceProvider.GetRequiredService<EventLog>().Add(Checked + " 2"));
                })
                .Build();

            Assert.Throws<InvalidOperationException>(() => host.ThrowIfStartupCheckBypassed());
        }

        [Fact(Timeout = 60000)]
        public async Task TwoChecks_BothRun_InTheOrderTheyWereAdded()
        {
            var eventLog = new EventLog();
            // Built on another thread, so that a build that never returns fails the test instead of blocking it.
            using var host = await Task.Run(() => new HostBuilder()
                .ConfigureServices(services =>
                {
                    services.AddSingleton(eventLog);
                    services.AddSingleton<IHostLifetime, RecordingHostLifetime>();
                    services.AddStartupCheck(serviceProvider => serviceProvider.GetRequiredService<EventLog>().Add(Checked + " 1"));
                    services.AddStartupCheck(serviceProvider => serviceProvider.GetRequiredService<EventLog>().Add(Checked + " 2"));
                    services.AddHostedService<RecordingService>();
                })
                .Build(), TestContext.Current.CancellationToken).WaitAsync(HostTimeout, TestContext.Current.CancellationToken);

            await host.StartAsync(TestContext.Current.CancellationToken).WaitAsync(HostTimeout, TestContext.Current.CancellationToken);
            await host.StopAsync(TestContext.Current.CancellationToken).WaitAsync(HostTimeout, TestContext.Current.CancellationToken);

            Assert.Equal(new[] { LifetimeStarted, Checked + " 1", Checked + " 2", ServiceCreated, ServiceStarted, LifetimeStopped }, eventLog.Events);
            host.ThrowIfStartupCheckBypassed();
        }

        [Fact(Timeout = 60000)]
        public async Task TheCheck_RunsAfterTheLifetimeHasStarted_AndBeforeAnyHostedServiceIsCreated()
        {
            var eventLog = new EventLog();
            using var host = BuildHost(eventLog, serviceProvider => serviceProvider.GetRequiredService<EventLog>().Add(Checked));

            await host.StartAsync(TestContext.Current.CancellationToken).WaitAsync(HostTimeout, TestContext.Current.CancellationToken);
            await host.StopAsync(TestContext.Current.CancellationToken).WaitAsync(HostTimeout, TestContext.Current.CancellationToken);

            Assert.Equal(new[] { LifetimeStarted, Checked, ServiceCreated, ServiceStarted, LifetimeStopped }, eventLog.Events);
        }

        [Fact(Timeout = 60000)]
        public async Task WhileTheLifetimesStartIsPending_NeitherTheCheckNorAnyHostedServiceHasRun()
        {
            var eventLog = new EventLog();
            var lifetime = new GatedHostLifetime(eventLog);
            using var host = new HostBuilder()
                .ConfigureServices(services =>
                {
                    services.AddSingleton(eventLog);
                    services.AddSingleton<IHostLifetime>(lifetime);
                    services.AddStartupCheck(serviceProvider => serviceProvider.GetRequiredService<EventLog>().Add(Checked));
                    services.AddHostedService<RecordingService>();
                })
                .Build();

            var start = host.StartAsync(TestContext.Current.CancellationToken);
            await lifetime.Called.WaitAsync(HostTimeout, TestContext.Current.CancellationToken);
            await Task.Delay(TimeSpan.FromMilliseconds(200), TestContext.Current.CancellationToken);

            Assert.Empty(eventLog.Events);
            Assert.False(start.IsCompleted);

            lifetime.OpenGate();
            await start.WaitAsync(HostTimeout, TestContext.Current.CancellationToken);
            await host.StopAsync(TestContext.Current.CancellationToken).WaitAsync(HostTimeout, TestContext.Current.CancellationToken);

            Assert.Equal(new[] { LifetimeStarted, Checked, ServiceCreated, ServiceStarted }, eventLog.Events);
        }

        [Fact(Timeout = 60000)]
        public async Task AFailedCheck_FailsTheStart_AfterTheLifetimeHasStarted_WithoutCreatingAnyHostedService()
        {
            var eventLog = new EventLog();
            var checkFailure = new InvalidOperationException("Simulated check failure.");
            using var host = BuildHost(eventLog, _ => throw checkFailure);

            var exception = await Assert.ThrowsAnyAsync<Exception>(() => host.StartAsync(TestContext.Current.CancellationToken).WaitAsync(HostTimeout, TestContext.Current.CancellationToken));

            Assert.Same(checkFailure, exception);
            Assert.Equal(new[] { LifetimeStarted }, eventLog.Events);
        }

        [Fact(Timeout = 60000)]
        public async Task AFailedCheck_DoesNotStopTheApplication_AndDisposingTheHostDisposesTheWrappedLifetimeOnce()
        {
            var eventLog = new EventLog();
            var checkFailure = new InvalidOperationException("Simulated check failure.");
            var host = BuildHost(eventLog, _ => throw checkFailure);
            host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.Register(() => eventLog.Add(ApplicationStopping));

            var exception = await Assert.ThrowsAnyAsync<Exception>(() => host.StartAsync(TestContext.Current.CancellationToken).WaitAsync(HostTimeout, TestContext.Current.CancellationToken));
            host.Dispose();

            Assert.Same(checkFailure, exception);
            Assert.Equal(new[] { LifetimeStarted, LifetimeDisposed }, eventLog.Events);
        }

        [Fact(Timeout = 60000)]
        public async Task DisposingTheHost_DisposesTheWrappedLifetime()
        {
            var eventLog = new EventLog();
            var host = BuildHost(eventLog, _ => { });
            await host.StartAsync(TestContext.Current.CancellationToken).WaitAsync(HostTimeout, TestContext.Current.CancellationToken);
            await host.StopAsync(TestContext.Current.CancellationToken).WaitAsync(HostTimeout, TestContext.Current.CancellationToken);

            host.Dispose();

            Assert.Equal(LifetimeDisposed, eventLog.Events.Last());
            Assert.Single(eventLog.Events, name => name == LifetimeDisposed);
        }

        [Fact]
        public void TheLifetimeRegisteredLast_IsTheOneWrapped()
        {
            var eventLog = new EventLog();
            using var host = BuildHost(eventLog, _ => { });

            var lifetime = Assert.IsType<StartupCheckHostLifetime>(host.Services.GetRequiredService<IHostLifetime>());

            Assert.IsType<RecordingHostLifetime>(lifetime.InnerLifetime);
            // Replaced, not added beside the wrapper. The host's default ConsoleLifetime stays registered before both, unused, as it does without the wrapper.
            Assert.DoesNotContain(host.Services.GetServices<IHostLifetime>(), registered => registered is RecordingHostLifetime);
        }

        [Fact]
        public void OfATypeRegistrationAndAFactoryRegistrationAfterIt_TheFactoryRegistrationIsWrapped_AndTheTypeIsNeverCreated()
        {
            var eventLog = new EventLog();
            using var host = new HostBuilder()
                .ConfigureServices(services =>
                {
                    services.AddSingleton(eventLog);
                    services.AddSingleton<IHostLifetime, OtherHostLifetime>();
                    services.AddSingleton<IHostLifetime>(serviceProvider => new RecordingHostLifetime(serviceProvider.GetRequiredService<EventLog>()));
                    services.AddStartupCheck(_ => { });
                })
                .Build();

            var lifetime = Assert.IsType<StartupCheckHostLifetime>(host.Services.GetRequiredService<IHostLifetime>());

            Assert.IsType<RecordingHostLifetime>(lifetime.InnerLifetime);
            Assert.DoesNotContain(OtherLifetimeCreated, eventLog.Events);
        }

        [Fact]
        public void ALifetimeRegisteredAsAnInstance_IsWrapped_AndTheHostDoesNotDisposeIt()
        {
            var instance = new InstanceHostLifetime();
            var host = new HostBuilder()
                .ConfigureServices(services =>
                {
                    services.AddSingleton<IHostLifetime>(instance);
                    services.AddStartupCheck(_ => { });
                })
                .Build();

            var lifetime = Assert.IsType<StartupCheckHostLifetime>(host.Services.GetRequiredService<IHostLifetime>());
            host.Dispose();

            Assert.Same(instance, lifetime.InnerLifetime);
            Assert.False(instance.Disposed);
        }

        [Fact]
        public void AKeyedLifetimeRegisteredLast_IsIgnored()
        {
            var eventLog = new EventLog();
            using var host = new HostBuilder()
                .ConfigureServices(services =>
                {
                    services.AddSingleton(eventLog);
                    services.AddSingleton<IHostLifetime, RecordingHostLifetime>();
                    services.AddKeyedSingleton<IHostLifetime, OtherHostLifetime>("another lifetime");
                    services.AddStartupCheck(_ => { });
                })
                .Build();

            var lifetime = Assert.IsType<StartupCheckHostLifetime>(host.Services.GetRequiredService<IHostLifetime>());

            Assert.IsType<RecordingHostLifetime>(lifetime.InnerLifetime);
            Assert.DoesNotContain(OtherLifetimeCreated, eventLog.Events);
        }

        [Fact]
        public void WithoutALifetimeOfItsOwn_TheHostsDefaultConsoleLifetimeIsWrapped()
        {
            using var host = new HostBuilder()
                .ConfigureServices(services => services.AddStartupCheck(_ => { }))
                .Build();

            var lifetime = Assert.IsType<StartupCheckHostLifetime>(host.Services.GetRequiredService<IHostLifetime>());

            Assert.IsType<ConsoleLifetime>(lifetime.InnerLifetime);
        }

        [Fact]
        public void WithNoLifetimeRegistered_RegisteringTheCheckFails()
        {
            var services = new ServiceCollection();

            Assert.Throws<InvalidOperationException>(() => services.AddStartupCheck(_ => { }));
        }

        [Fact]
        public void ALifetimeRegisteredAfterTheCheck_IsDetectedByTheGuard()
        {
            var eventLog = new EventLog();
            using var host = new HostBuilder()
                .ConfigureServices(services =>
                {
                    services.AddSingleton(eventLog);
                    services.AddSingleton<IHostLifetime, RecordingHostLifetime>();
                    services.AddStartupCheck(_ => { });
                    services.AddSingleton<IHostLifetime, OtherHostLifetime>();
                })
                .Build();

            Assert.IsType<OtherHostLifetime>(host.Services.GetRequiredService<IHostLifetime>());
            Assert.Throws<InvalidOperationException>(host.ThrowIfStartupCheckBypassed);
        }

        [Fact]
        public void WithTheWrapperInUse_TheGuardDoesNotThrow()
        {
            var eventLog = new EventLog();
            using var host = BuildHost(eventLog, _ => { });

            host.ThrowIfStartupCheckBypassed();
        }
    }
}
