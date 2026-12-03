using Microsoft.Extensions.Hosting.WindowsServices;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Coordination;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Startup;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Logging;
using NLog;
using NLog.Extensions.Logging;
using System.Runtime.Versioning;
using System.ServiceProcess;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher
{
    /// <summary>
    /// The main program. Handles initialization of logging and configuration settings and instantiates the application's
    /// services.
    /// </summary>
    public class Program
    {
        /// <summary>
        /// The Windows service's name, which the publisher's host and the refusal host both connect to the service manager
        /// as.
        /// </summary>
        internal const string WindowsServiceName = "CloudAnalyticsPublisher";

        /// <summary>
        /// The refusal's reason when building the host failed for a reason other than a refused setting, whose error is
        /// logged first.
        /// </summary>
        internal const string HostNotBuiltReason = "The settings or the host could not be loaded; see the error above.";

        /// <summary>
        /// How long the refusal host waits, once started, before it refuses the start: time for the Windows service manager
        /// to see the service running before it stops, which avoids a race inside <see cref="ServiceBase"/> between its
        /// report that the service is running and the stop's reports. The refusal host can't poll the service's status by
        /// name instead: the service may be installed under another name.
        /// </summary>
        internal static readonly TimeSpan RefusalDelay = TimeSpan.FromSeconds(2);

        /// <summary>
        /// The main entry point for the application.
        /// </summary>
        /// <param name="args">Command-line arguments.</param>
        /// <returns>The process's exit code, one of <see cref="PublisherExitCodes"/>.</returns>
        public static async Task<int> Main(string[] args)
        {
            try
            {
                return await RunAsync(() => BuildHost(args), WindowsServiceHelpers.IsWindowsService(), RunRefusalHostAsync);
            }
            finally
            {
                // Ensure to flush and stop internal timers/threads before application-exit (Avoid segmentation fault on Linux)
                LogManager.Shutdown();
            }
        }

        /// <summary>
        /// Builds the publisher's host and runs it until it stops. If building the host fails (start-up step 1 refuses a
        /// setting, <c>appsettings.json</c> can't be read, or anything else throws) and the process runs as a Windows
        /// service, the refusal goes through <paramref name="runRefusalHostAsync"/>, so that the service manager sees the
        /// service start and then stop with exit code 1, and its recovery actions restart it. Anywhere else the failure is
        /// logged and the exit code is 1, which a service manager such as systemd restarts after.
        /// </summary>
        /// <param name="buildHost">Builds the publisher's host.</param>
        /// <param name="runsAsWindowsService">Whether the process runs as a Windows service.</param>
        /// <param name="runRefusalHostAsync">Given the refusal's reason, reports it to the Windows service manager and
        /// returns the exit code.</param>
        /// <returns>The process's exit code, one of <see cref="PublisherExitCodes"/>.</returns>
        internal static async Task<int> RunAsync(Func<IHost> buildHost, bool runsAsWindowsService, Func<string, Task<int>> runRefusalHostAsync)
        {
            var logger = LogManager.GetCurrentClassLogger();
            IHost host;
            try
            {
                host = buildHost();
            }
            catch (Exception ex) when (runsAsWindowsService)
            {
                return await RefuseAsWindowsServiceAsync(logger, ex, runRefusalHostAsync);
            }
            catch (Exception ex)
            {
                return LogStartFailure(logger, ex);
            }

            try
            {
                // Resolved before the run, which disposes the host's services when it ends.
                var stopper = host.Services.GetRequiredService<IPublisherStopper>();
                await host.RunAsync();
                return stopper.ExitCode;
            }
            catch (Exception ex)
            {
                return LogStartFailure(logger, ex);
            }
        }

        /// <summary>
        /// Reports a host that couldn't be built through the refusal host. A refusal's message is logged once, by the
        /// refusal host's stopper, in the words logged here otherwise; any other exception is logged here first, and the
        /// refusal's reason points at it. If the refusal host fails too, both are logged and the exit code is 1.
        /// </summary>
        static async Task<int> RefuseAsWindowsServiceAsync(Logger logger, Exception exception, Func<string, Task<int>> runRefusalHostAsync)
        {
            var refusal = FindRefusal(exception);
            if (refusal == null)
            {
                LogStartFailure(logger, exception);
            }
            try
            {
                return await runRefusalHostAsync(refusal?.Message ?? HostNotBuiltReason);
            }
            catch (Exception refusalHostException)
            {
                if (refusal != null)
                {
                    LogStartFailure(logger, exception);
                }
                return LogStartFailure(logger, refusalHostException);
            }
        }

        /// <summary>
        /// Logs a failure to start: a refusal's message alone, or any other exception with its stack.
        /// </summary>
        /// <returns><see cref="PublisherExitCodes.StartupRefused"/>.</returns>
        static int LogStartFailure(Logger logger, Exception ex)
        {
            if (FindRefusal(ex) is { } refusal)
            {
                logger.Error($"The Cloud Analytics Publisher can't start. {refusal.Message}");
            }
            else
            {
                // NLog: catch any exception and log it.
                logger.Error(ex, $"Stopped application because of exception: \nMESSAGE [{ex.Message}]; \nSOURCE [{ex.Source}]; \nSTACK TRACE [{ex.StackTrace}]");
            }
            return PublisherExitCodes.StartupRefused;
        }

        static StartupRefusedException? FindRefusal(Exception ex)
        {
            return ex as StartupRefusedException ?? ex.InnerException as StartupRefusedException;
        }

        /// <summary>
        /// Builds the publisher's host. Start-up step 1, reading the settings, runs here.
        /// </summary>
        static IHost BuildHost(string[] args)
        {
            var hostBuilder = Host.CreateDefaultBuilder(args);

            // Conditionally configure the host for Windows Service or Linux Systemd.
            if (OperatingSystem.IsWindows())
            {
                hostBuilder.UseWindowsService(options =>
                {
                    // Set the name for the Windows service.
                    options.ServiceName = WindowsServiceName;
                });
            }
            else if (OperatingSystem.IsLinux())
            {
                hostBuilder.UseSystemd();
            }

            hostBuilder.ConfigureLogging((context, logging) => ConfigureLogging(logging))
            .ConfigureServices((hostContext, services) =>
            {
                // Start-up step 1: the settings, read before anything connects, so a refusal needs no database.
                var settings = PublisherSettingsReader.Read(hostContext.Configuration, AppContext.BaseDirectory);
                services
                    .AddSingleton(TimeProvider.System)
                    .AddSingleton(settings)
                    .AddSingleton<IDatabaseConfiguration>(new PublisherDatabaseConfiguration(settings))
                    .AddTransient<IExceptionHelper, ExceptionHelper>()
                    .AddTransient<IAdapterDatabaseConnectionInfoContainer, AdapterDatabaseConnectionInfoContainer>()
                    .AddTransient<AdapterDatabaseUnitOfWorkContext>()
                    .AddTransient<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>, GenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>()
                    .AddSingleton<IDatabaseValidator, DatabaseValidator>()
                    .AddSingleton<IGcapDatabaseValidator, GcapDatabaseValidator>()
                    .AddSingleton<IPublisherLeaseStore>(serviceProvider => new PublisherLeaseStore(serviceProvider.GetRequiredService<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>()))
                    .AddSingleton<IReadConnectionCloser>(serviceProvider => new PublisherReadConnectionCloser(serviceProvider.GetRequiredService<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>()))
                    .AddSingleton<ReadGate>()
                    .AddSingleton(serviceProvider => new PublisherStopper(
                        serviceProvider.GetRequiredService<IHostApplicationLifetime>(),
                        OperatingSystem.IsWindows() ? WindowsServiceExitCodeReporter(serviceProvider.GetRequiredService<IHostLifetime>()) : null))
                    .AddSingleton<IPublisherStopper>(serviceProvider => serviceProvider.GetRequiredService<PublisherStopper>())
                    .AddSingleton<IDestinationFactory, DestinationFactory>()
                    .AddSingleton<IStartupSteps, PublisherStartupSteps>()
                    .AddSingleton<IPublishCycleFactory, PublishCycleFactory>()
                    .AddHostedService<PublisherService>();
            });

            return hostBuilder.Build();
        }

        /// <summary>
        /// Runs the refusal host (<see cref="StartupRefusalHost"/>) as the Windows service, with the publisher's logging.
        /// It's built from a plain <see cref="HostBuilder"/>, which reads no settings: <c>appsettings.json</c> may be what
        /// couldn't be read.
        /// </summary>
        static Task<int> RunRefusalHostAsync(string reason)
        {
            var hostBuilder = new HostBuilder();
            if (OperatingSystem.IsWindows())
            {
                hostBuilder.UseWindowsService(options => options.ServiceName = WindowsServiceName);
            }
            hostBuilder.ConfigureLogging((context, logging) => ConfigureLogging(logging));
            return StartupRefusalHost.RunAsync(hostBuilder, reason, serviceProvider => OperatingSystem.IsWindows() ? WindowsServiceExitCodeReporter(serviceProvider.GetRequiredService<IHostLifetime>()) : null, RefusalDelay, TimeProvider.System);
        }

        /// <summary>
        /// Logs through NLog alone, at every level that <c>nlog.config</c> lets through.
        /// </summary>
        static void ConfigureLogging(ILoggingBuilder logging)
        {
            logging.ClearProviders();
            logging.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.Trace);
            logging.AddNLog();
        }

        /// <summary>
        /// When the host runs as a Windows service, returns what hands a stop's exit code to the service manager: the
        /// host's <see cref="ServiceBase.ExitCode"/>, which the manager receives when the service stops, so its recovery
        /// actions restart a service that stopped with exit code 1 or 2. Null when the host isn't a service (run by hand).
        /// </summary>
        [SupportedOSPlatform("windows")]
        internal static Action<int>? WindowsServiceExitCodeReporter(IHostLifetime hostLifetime)
        {
            return hostLifetime is ServiceBase service ? code => service.ExitCode = code : null;
        }
    }
}
