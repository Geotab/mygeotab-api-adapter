using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MyGeotabAPIAdapter
{
    /// <summary>
    /// Wraps the host's <see cref="IHostLifetime"/> so that a startup check, such as the adapter database's version check, runs after the lifetime has started and before the host creates any hosted service. Register it with <see cref="StartupCheckHostLifetimeExtensions.AddStartupCheck(IServiceCollection, Action{IServiceProvider})"/>.
    /// <para>
    /// Run as a Windows service, the inner lifetime's start completes when the Service Control Manager has handed the process its start request. The service reports itself running at that moment, alongside the check, and <c>sc start</c> has already returned successfully, so a failure from then on ends a service that the Service Control Manager treats as started. A check that fails earlier, for example while the host is being built, ends the process before the service has connected to the Service Control Manager: <c>sc start</c> fails with error 1053, and Windows service recovery doesn't restart a service that never started. A check that fails here instead makes the host's <c>StartAsync</c> throw, so the process ends abnormally and recovery restarts it, as it does when a service fails later (see <see cref="ServiceFailureProcessTerminator"/>). A check that keeps failing, for example against a database at the wrong version, therefore makes a service set to restart on failure restart repeatedly, as systemd's <c>Restart=always</c> already does.
    /// </para>
    /// <para>
    /// The check can't be a hosted service: the host creates every hosted service before it starts any of them, and some create database rows in their constructors, which must not happen before the check has passed. The host calls <see cref="WaitForStartAsync(CancellationToken)"/> before it creates them.
    /// </para>
    /// <para>
    /// It doesn't suit a host that inspects its lifetime's concrete type, for example code that checks whether the <see cref="IHostLifetime"/> is a <c>ServiceBase</c> to report a service exit code: the wrapper hides the inner lifetime's type.
    /// </para>
    /// </summary>
    public sealed class StartupCheckHostLifetime : IHostLifetime
    {
        readonly IHostLifetime innerLifetime;
        readonly Action check;

        /// <summary>
        /// Initializes a new instance of the <see cref="StartupCheckHostLifetime"/> class.
        /// </summary>
        /// <param name="innerLifetime">The lifetime that the host would otherwise use, such as the Windows service, systemd or console lifetime.</param>
        /// <param name="check">The check. It throws to refuse the start.</param>
        public StartupCheckHostLifetime(IHostLifetime innerLifetime, Action check)
        {
            this.innerLifetime = innerLifetime ?? throw new ArgumentNullException(nameof(innerLifetime));
            this.check = check ?? throw new ArgumentNullException(nameof(check));
        }

        /// <summary>
        /// Gets the wrapped lifetime.
        /// </summary>
        internal IHostLifetime InnerLifetime => innerLifetime;

        /// <inheritdoc/>
        public async Task WaitForStartAsync(CancellationToken cancellationToken)
        {
            await innerLifetime.WaitForStartAsync(cancellationToken);
            check();
        }

        /// <inheritdoc/>
        public Task StopAsync(CancellationToken cancellationToken) => innerLifetime.StopAsync(cancellationToken);
    }

    /// <summary>
    /// Registers <see cref="StartupCheckHostLifetime"/>, and checks that the host uses it.
    /// </summary>
    public static class StartupCheckHostLifetimeExtensions
    {
        /// <summary>
        /// Wraps the <see cref="IHostLifetime"/> registered last, which is the one the host would use, in a <see cref="StartupCheckHostLifetime"/> that runs <paramref name="check"/>. Call it after the lifetime has been chosen: after <c>UseWindowsService</c> or <c>UseSystemd</c>, for example from <c>ConfigureServices</c>. The wrapped lifetime's registration is kept, with the same lifetime, as a keyed service under a key of this call's own that only the wrapper resolves, so the service provider still creates and disposes it (and doesn't dispose an instance registered as one). Calling it again wraps the wrapper, and the checks run in the order they were added. A lifetime registered after a call replaces that call's wrapper, so its check would not run; <see cref="ThrowIfStartupCheckBypassed(IHost)"/> detects that.
        /// </summary>
        /// <param name="services">The host's services.</param>
        /// <param name="check">The check, given the host's services. It throws to refuse the start.</param>
        /// <returns><paramref name="services"/>.</returns>
        /// <exception cref="InvalidOperationException">No <see cref="IHostLifetime"/> is registered.</exception>
        public static IServiceCollection AddStartupCheck(this IServiceCollection services, Action<IServiceProvider> check)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(check);
            var innerDescriptor = services.LastOrDefault(descriptor => descriptor.ServiceType == typeof(IHostLifetime) && descriptor.IsKeyedService == false)
                ?? throw new InvalidOperationException($"No {nameof(IHostLifetime)} is registered, so there is none to wrap.");
            var innerLifetimeKey = new object();
            services.AddSingleton(new StartupCheckRegistration());
            services.Remove(innerDescriptor);
            services.Add(CreateKeyedDescriptor(innerDescriptor, innerLifetimeKey));
            services.AddSingleton<IHostLifetime>(serviceProvider => new StartupCheckHostLifetime(serviceProvider.GetRequiredKeyedService<IHostLifetime>(innerLifetimeKey), () => check(serviceProvider)));
            return services;
        }

        /// <summary>
        /// Throws if the host doesn't use every <see cref="StartupCheckHostLifetime"/> that <see cref="AddStartupCheck(IServiceCollection, Action{IServiceProvider})"/> registered, because another <see cref="IHostLifetime"/> was registered after one of them, so its start-up check would not run. Call it after the host has been built and before it is started. The host already holds its lifetime, so this creates nothing.
        /// </summary>
        /// <param name="host">The built host.</param>
        /// <exception cref="InvalidOperationException">The host's lifetime isn't a <see cref="StartupCheckHostLifetime"/>.</exception>
        public static void ThrowIfStartupCheckBypassed(this IHost host)
        {
            ArgumentNullException.ThrowIfNull(host);
            var lifetime = host.Services.GetRequiredService<IHostLifetime>();
            if (lifetime is not StartupCheckHostLifetime)
            {
                throw new InvalidOperationException($"The host's {nameof(IHostLifetime)} is a {lifetime.GetType().FullName}, not a {nameof(StartupCheckHostLifetime)}: another {nameof(IHostLifetime)} was registered after {nameof(AddStartupCheck)}, so the start-up check would not run.");
            }
            var wrappers = 0;
            for (var wrapped = lifetime; wrapped is StartupCheckHostLifetime wrapper; wrapped = wrapper.InnerLifetime)
            {
                wrappers++;
            }
            var registrations = host.Services.GetServices<StartupCheckRegistration>().Count();
            if (wrappers != registrations)
            {
                throw new InvalidOperationException($"The host's {nameof(IHostLifetime)} runs {wrappers} of the {registrations} start-up checks registered: another {nameof(IHostLifetime)} was registered between two calls of {nameof(AddStartupCheck)}, so the earlier checks would not run.");
            }
        }

        /// <summary>
        /// Registered once by each call of <see cref="AddStartupCheck(IServiceCollection, Action{IServiceProvider})"/>, so that <see cref="ThrowIfStartupCheckBypassed(IHost)"/> can count them.
        /// </summary>
        sealed class StartupCheckRegistration
        {
        }

        /// <summary>
        /// Returns <paramref name="innerDescriptor"/>'s registration, in the same form and with the same lifetime, keyed with <paramref name="key"/>.
        /// </summary>
        static ServiceDescriptor CreateKeyedDescriptor(ServiceDescriptor innerDescriptor, object key)
        {
            if (innerDescriptor.ImplementationInstance != null)
            {
                return new ServiceDescriptor(typeof(IHostLifetime), key, innerDescriptor.ImplementationInstance);
            }
            if (innerDescriptor.ImplementationFactory != null)
            {
                var factory = innerDescriptor.ImplementationFactory;
                return new ServiceDescriptor(typeof(IHostLifetime), key, (serviceProvider, _) => factory(serviceProvider), innerDescriptor.Lifetime);
            }
            return new ServiceDescriptor(typeof(IHostLifetime), key, innerDescriptor.ImplementationType!, innerDescriptor.Lifetime);
        }
    }
}
