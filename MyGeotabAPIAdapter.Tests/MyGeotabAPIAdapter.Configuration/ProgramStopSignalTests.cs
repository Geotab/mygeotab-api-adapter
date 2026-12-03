using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.Caches;
using MyGeotabAPIAdapter.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The shared stop signal (<see cref="IAdapterStopTokens"/>) as each adapter's own <c>Program.CreateHostBuilder</c> wires
    /// it: the API Adapter registers <see cref="AdapterStopSignaller"/> in the place its remarks require, and in each
    /// adapter dependency injection gives every database object cache the adapter's stop signals, so that a stop ends a
    /// cache update's retries. The hosts are built, never started, over the adapter's shipped configuration file with a
    /// PostgreSQL connection string to a port that refuses connections, as in <see cref="ProgramStartupCheckTests"/>, so
    /// nothing is ever reached.
    /// </summary>
    public class ProgramStopSignalTests
    {
        // How long a cache update given stop signals that are already cancelled may take to end. It ends before its first
        // attempt; the margin is for a busy machine.
        static readonly TimeSpan PromptStopLimit = TimeSpan.FromSeconds(5);

        static Dictionary<string, string> ApiAdapterSettings(bool enableBatchManifest) => new()
        {
            ["DatabaseSettings:DatabaseProviderType"] = "PostgreSQL",
            ["DatabaseSettings:DatabaseConnectionString"] = ProgramStartupCheckTests.RefusedConnectionString,
            ["LoginSettings:MyGeotabServer"] = "example.invalid",
            ["LoginSettings:MyGeotabDatabase"] = "example",
            ["LoginSettings:MyGeotabUser"] = "nobody@example.invalid",
            ["LoginSettings:MyGeotabPassword"] = "x",
            ["AppSettings:CloudAnalyticsPublisher:EnableBatchManifest"] = enableBatchManifest ? "true" : "false",
        };

        static Dictionary<string, string> DigAdapterSettings() => new()
        {
            ["DatabaseSettings:DatabaseProviderType"] = "PostgreSQL",
            ["DatabaseSettings:DatabaseConnectionString"] = ProgramStartupCheckTests.RefusedConnectionString,
            ["MyAdminSettings:MyAdminAPIEndpoint"] = "https://example.invalid/",
            ["DIGSettings:DIGAPIEndpoint"] = "https://example.invalid/",
        };

        /// <summary>
        /// Builds a host from <paramref name="hostBuilder"/>, an adapter's own builder, over the shipped configuration file
        /// in <paramref name="projectFolderName"/> with <paramref name="settings"/> over it, and returns it with the
        /// registrations as the adapter made them. If <paramref name="adapterStopTokens"/> is given, it replaces the
        /// adapter's own stop signals.
        /// </summary>
        static (IHost Host, List<ServiceDescriptor> Registrations) BuildHost(IHostBuilder hostBuilder, string projectFolderName, IDictionary<string, string> settings,
            IAdapterStopTokens adapterStopTokens = null)
        {
            List<ServiceDescriptor> registrations = null;
            var host = ProgramStartupCheckTests.UseShippedConfiguration(hostBuilder, projectFolderName, settings)
                .ConfigureServices(services =>
                {
                    registrations = services.ToList();
                    if (adapterStopTokens != null)
                    {
                        services.RemoveAll<IAdapterStopTokens>();
                        services.AddSingleton(adapterStopTokens);
                    }
                })
                .Build();
            return (host, registrations);
        }

        static bool IsDatabaseObjectCache(Type implementationType) =>
            implementationType != null && implementationType.IsGenericType
            && (implementationType.GetGenericTypeDefinition() == typeof(AdapterGenericDbObjectCache<>)
                || implementationType.GetGenericTypeDefinition() == typeof(GenericGeotabGUIDCacheableDbObjectCache2<,>));

        /// <summary>
        /// Resolves every database object cache that <paramref name="registrations"/> register from <paramref name="host"/>,
        /// whose stop signals are already cancelled, and asserts that the first update of each ends at once with an
        /// <see cref="OperationCanceledException"/>. A cache resolved without the stop signals would try the database
        /// instead, and keep retrying the refused connection. Returns the caches' types.
        /// </summary>
        /// <param name="host">The adapter's host.</param>
        /// <param name="registrations">The adapter's registrations.</param>
        /// <param name="cancellationToken">The test's cancellation token.</param>
        static async Task<List<Type>> AssertEveryCacheEndsItsUpdateAtTheStopAsync(IHost host, List<ServiceDescriptor> registrations, CancellationToken cancellationToken)
        {
            var cacheServiceTypes = registrations.Where(registration => IsDatabaseObjectCache(registration.ImplementationType))
                .Select(registration => registration.ServiceType).ToList();
            var failures = new List<string>();
            var cacheTypes = new List<Type>();
            foreach (var cacheServiceType in cacheServiceTypes)
            {
                var cache = host.Services.GetRequiredService(cacheServiceType);
                cacheTypes.Add(cache.GetType());
                var cacheName = $"{cache.GetType().Name}<{string.Join(", ", cache.GetType().GetGenericArguments().Select(type => type.Name))}>";
                var initialize = (Task)cache.GetType().GetMethod("InitializeAsync", new[] { typeof(Databases) }).Invoke(cache, new object[] { Databases.AdapterDatabase });
                try
                {
                    await initialize.WaitAsync(PromptStopLimit, cancellationToken);
                    failures.Add($"{cacheName}: the update completed.");
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception exception)
                {
                    failures.Add($"{cacheName}: {exception.GetType().Name}: {exception.Message}");
                }
            }
            Assert.True(failures.Count == 0, $"Caches whose update didn't end at the stop:{Environment.NewLine}{string.Join(Environment.NewLine, failures)}");
            return cacheTypes;
        }

        /// <summary>
        /// The API Adapter registers the terminator first, the signaller right after it, and every service after both,
        /// the writer heartbeat service included when the batch manifest is on (see the signaller's remarks). The
        /// signaller and every service share the one <see cref="AdapterStopTokens"/>.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void APIAdapter_RegistersTheStopSignallerRightAfterTheTerminator_AndBeforeEveryService(bool enableBatchManifest)
        {
            var (host, registrations) = BuildHost(global::MyGeotabAPIAdapter.Program.CreateHostBuilder([]), "MyGeotabAPIAdapter", ApiAdapterSettings(enableBatchManifest));
            using (host)
            {
                var hostedServices = registrations.Where(registration => registration.ServiceType == typeof(IHostedService))
                    .Select(registration => registration.ImplementationType).ToList();
                var terminatorIndex = hostedServices.IndexOf(typeof(ServiceFailureProcessTerminator));
                var signallerIndex = hostedServices.IndexOf(typeof(AdapterStopSignaller));
                Assert.True(terminatorIndex >= 0, "ServiceFailureProcessTerminator is not registered.");
                Assert.Equal(terminatorIndex + 1, signallerIndex);
                var adapterServicesBeforeTheSignaller = hostedServices.Take(signallerIndex).Where(type => type?.Assembly == typeof(Orchestrator2).Assembly);
                Assert.Empty(adapterServicesBeforeTheSignaller);
                Assert.True(hostedServices.IndexOf(typeof(Orchestrator2)) > signallerIndex);
                if (enableBatchManifest)
                {
                    Assert.Equal(signallerIndex + 1, hostedServices.IndexOf(typeof(GcapWriterHeartbeatService)));
                }
                else
                {
                    Assert.DoesNotContain(typeof(GcapWriterHeartbeatService), hostedServices);
                }

                Assert.Same(host.Services.GetRequiredService<AdapterStopTokens>(), host.Services.GetRequiredService<IAdapterStopTokens>());
            }
        }

        /// <summary>
        /// The API Adapter's database object caches, of both kinds, get the adapter's stop signals from dependency
        /// injection.
        /// </summary>
        [Fact(Timeout = 60000)]
        public async Task APIAdapter_GivesEveryDatabaseObjectCacheTheAdapterStopTokens()
        {
            using var adapterStopTokens = SwappableAdapterStopTokens.CreateStopped();
            var (host, registrations) = BuildHost(global::MyGeotabAPIAdapter.Program.CreateHostBuilder([]), "MyGeotabAPIAdapter", ApiAdapterSettings(false), adapterStopTokens);
            using (host)
            {
                var cacheTypes = await AssertEveryCacheEndsItsUpdateAtTheStopAsync(host, registrations, TestContext.Current.CancellationToken);

                Assert.Contains(cacheTypes, type => type.GetGenericTypeDefinition() == typeof(AdapterGenericDbObjectCache<>));
                Assert.Contains(cacheTypes, type => type.GetGenericTypeDefinition() == typeof(GenericGeotabGUIDCacheableDbObjectCache2<,>));
            }
        }

        /// <summary>
        /// The same holds for the DIG Adapter's database object cache, which its service tracker reloads.
        /// </summary>
        [Fact(Timeout = 60000)]
        public async Task DIGAdapter_GivesItsDatabaseObjectCacheTheAdapterStopTokens()
        {
            using var adapterStopTokens = SwappableAdapterStopTokens.CreateStopped();
            var (host, registrations) = BuildHost(global::GeotabDIGAdapter.Program.CreateHostBuilder([]), "GeotabDIGAdapter", DigAdapterSettings(), adapterStopTokens);
            using (host)
            {
                var cacheTypes = await AssertEveryCacheEndsItsUpdateAtTheStopAsync(host, registrations, TestContext.Current.CancellationToken);

                Assert.NotEmpty(cacheTypes);
            }
        }
    }
}
