using Geotab.Checkmate.ObjectModel;
using Geotab.Checkmate.ObjectModel.Charging;
using Geotab.Checkmate.ObjectModel.Engine;
using Geotab.Checkmate.ObjectModel.Exceptions;
using Geotab.Checkmate.ObjectModel.Fuel;
using System;
using System.Collections.Generic;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.Caches;
using MyGeotabAPIAdapter.Database.EntityMappers;
using MyGeotabAPIAdapter.Database.EntityPersisters;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.DataEnhancement;
using MyGeotabAPIAdapter.Geospatial;
using MyGeotabAPIAdapter.GeotabObjectMappers;
using MyGeotabAPIAdapter.Helpers;
using MyGeotabAPIAdapter.Logging;
using MyGeotabAPIAdapter.MyGeotabAPI;
using MyGeotabAPIAdapter.Services;
using NLog;
using NLog.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Threading.Tasks;

namespace MyGeotabAPIAdapter
{
    /// <summary>
    /// The main program. Handles initialization of logging and configuration settings and instantiates the application's services.
    /// </summary>
    public class Program
    {
        /// <summary>
        /// The services that register with the state machine (<see cref="IStateMachine2{T}.RegisterService"/>). Each gets
        /// its <see cref="ServiceOptions"/> from this list, and the state machine starts out knowing each, so that the
        /// warning logged when services don't pause in time for database maintenance also names those that haven't yet
        /// registered. Database maintenance doesn't wait for a service to register. Every service that registers belongs
        /// here; a test checks that it is.
        /// </summary>
        internal static readonly IReadOnlyList<string> StateMachineServiceNames = new string[] { nameof(Orchestrator2), nameof(AuditLogProcessor2), nameof(BinaryDataProcessor2), nameof(ChargeEventProcessor2), nameof(ControllerProcessor2), nameof(DeviceProcessor2), nameof(DeviceStatusInfoProcessor2), nameof(DiagnosticProcessor2), nameof(DriverChangeProcessor2), nameof(DutyStatusAvailabilityProcessor2), nameof(DutyStatusLogProcessor2), nameof(DVIRLogManipulator2), nameof(DVIRLogProcessor2), nameof(ExceptionEventProcessor2), nameof(FailureModeProcessor2), nameof(FaultDataLocationService2), nameof(FaultDataProcessor2), nameof(FuelAndEnergyUsedProcessor2), nameof(GroupProcessor2), nameof(LogRecordProcessor2), nameof(RuleProcessor2), nameof(ShipmentLogProcessor2), nameof(StatusDataLocationService2), nameof(StatusDataProcessor2), nameof(TripProcessor2), nameof(UnitOfMeasureProcessor2), nameof(UserProcessor2), nameof(ZoneProcessor2), nameof(ZoneTypeProcessor2) };

        /// <summary>
        /// The main entry point for the application.
        /// </summary>
        /// <param name="args">Command-line arguments.</param>
        public static async Task Main(string[] args)
        {
            var logger = LogManager.GetCurrentClassLogger();
            try
            {
                var host = CreateHostBuilder(args).Build();
                host.ThrowIfStartupCheckBypassed();
                await host.RunAsync();
            }
            catch (Exception ex)
            {
                // NLog: catch any exception and log it.
                logger.Error(ex, $"Stopped application because of exception: \nMESSAGE [{ex.Message}]; \nSOURCE [{ex.Source}]; \nSTACK TRACE [{ex.StackTrace}]");
                throw; // Re-throw the exception to ensure the process terminates with an error code.
            }
            finally
            {
                // Ensure to flush and stop internal timers/threads before application-exit (Avoid segmentation fault on Linux)
                LogManager.Shutdown();
            }
        }

        /// <summary>
        /// Creates the host builder: the Windows service or systemd lifetime, logging, and the dependency injection registrations, including the start-up check that the host runs when it starts (see <see cref="StartupCheckHostLifetime"/>).
        /// </summary>
        /// <param name="args">Command-line arguments.</param>
        /// <returns>The host builder.</returns>
        internal static IHostBuilder CreateHostBuilder(string[] args)
        {
            var hostBuilder = Host.CreateDefaultBuilder(args);

            // Conditionally configure the host for Windows Service or Linux Systemd.
            if (OperatingSystem.IsWindows())
            {
                hostBuilder.UseWindowsService(options =>
                {
                    // Set the name for the Windows service.
                    options.ServiceName = "MyGeotabAPIAdapter";
                });
            }
            else if (OperatingSystem.IsLinux())
            {
                hostBuilder.UseSystemd();
            }

            hostBuilder.ConfigureLogging((context, logging) =>
            {
                logging.ClearProviders();
                logging.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.Trace);
                // NLog's configuration is nlog.config in the application folder; appsettings.json has no NLog section.
                logging.AddNLog();
            })
            .ConfigureServices((hostContext, services) =>
            {
                // Dependency injection registrations:
                IConfiguration configuration = hostContext.Configuration;
                HttpClient httpClient = new();
                services
                    // Miscellaneous:
                    .AddSingleton(httpClient)
                    .AddTransient<IDateTimeHelper, DateTimeHelper>()
                    .AddTransient<IEntityPersistenceLogger, EntityPersistenceLogger>()
                    .AddTransient<IExceptionHelper, ExceptionHelper>()
                    .AddTransient<IForeignKeyServiceDependencyMap, ForeignKeyServiceDependencyMap>()
                    .AddTransient<IGeospatialHelper, GeospatialHelper>()
                    .AddTransient<IGeotabIdConverter, GeotabIdConverter>()
                    .AddTransient<IHttpHelper, HttpHelper>()
                    .AddTransient<ILocationInterpolator, LocationInterpolator>()
                    .AddTransient<IMessageLogger, MessageLogger>()
                    .AddSingleton<IMyGeotabAPIHelper, MyGeotabAPIHelper>()
                    .AddTransient<IStringHelper, StringHelper>()
                    .AddSingleton<IUnknownDiagnosticIdTracker, UnknownDiagnosticIdTracker>()

                    // Models for Dependency Injection:
                    .AddTransient<DbDevice2>()
                    .AddTransient<DbDiagnostic2>()
                    .AddTransient<DbDiagnosticId2>()
                    .AddTransient<DbGroup2>()
                    .AddTransient<DbOServiceTracking>()
                    .AddTransient<DbOServiceTracking2>()
                    .AddTransient<DbRule2>()
                    .AddTransient<DbUser2>()
                    .AddTransient<DbZone2>()
                    .AddTransient<DbZoneType2>()

                    // Unit of Work:
                    .AddTransient<AdapterDatabaseUnitOfWorkContext>()
                    .AddTransient<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>, GenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>()

                    // Environment:
                    .AddSingleton<IAdapterEnvironment<DbOServiceTracking>, AdapterEnvironment<DbOServiceTracking>>()
                    .AddSingleton<IAdapterEnvironment<DbOServiceTracking2>, AdapterEnvironment<DbOServiceTracking2>>()
                    .AddSingleton<IAdapterEnvironmentValidator<DbOServiceTracking>, AdapterEnvironmentValidator<DbOServiceTracking>>()
                    .AddSingleton<IAdapterEnvironmentValidator<DbOServiceTracking2>, AdapterEnvironmentValidator<DbOServiceTracking2>>()
                    .AddSingleton<IOrchestratorServiceTracker, OrchestratorServiceTracker>()
                    .AddTransient<IPrerequisiteServiceChecker<DbOServiceTracking>, PrerequisiteServiceChecker<DbOServiceTracking>>()
                    .AddTransient<IPrerequisiteServiceChecker<DbOServiceTracking2>, PrerequisiteServiceChecker<DbOServiceTracking2>>()
                    .AddSingleton<IServiceTracker<DbOServiceTracking>, ServiceTracker<DbOServiceTracking>>()
                    .AddSingleton<IServiceTracker<DbOServiceTracking2>, ServiceTracker<DbOServiceTracking2>>()
                    .AddSingleton<IStateMachine<DbMyGeotabVersionInfo>, StateMachine<DbMyGeotabVersionInfo>>()

                    // Configuration:
                    .AddSingleton<IAdapterConfiguration, AdapterConfiguration>()
                    .AddSingleton<IDatabaseConfiguration>(sp => sp.GetRequiredService<IAdapterConfiguration>())
                    .AddTransient<IAdapterDatabaseConnectionInfoContainer, AdapterDatabaseConnectionInfoContainer>()
                    .AddSingleton<IAdapterDatabaseObjectNames, AdapterDatabaseObjectNames>()
                    .AddTransient<IConfigurationHelper, ConfigurationHelper>()

                    // Database Validator:
                    .AddSingleton<IDatabaseValidator, DatabaseValidator>()

                    // ExceptionEvents2's RuleId filled in once the rule reaches Rules2:
                    .AddSingleton<IExceptionEventRuleIdResolver, ExceptionEventRuleIdResolver>()

                    // Cloud Analytics Publisher batch manifest (used only with AppSettings:CloudAnalyticsPublisher:EnableBatchManifest on):
                    .AddSingleton<IGcapDatabaseValidator, GcapDatabaseValidator>()
                    .AddSingleton<IGcapManifestWriter, GcapManifestWriter>()
                    .AddSingleton<IGcapStartupChecker, GcapStartupChecker>()
                    .AddSingleton<IGcapBatchManifestRecorder, GcapBatchManifestRecorder>()
                    .AddSingleton<IGcapWriterStatusStore, GcapWriterStatusStore>()
                    .AddSingleton<IGcapWriterStatusReporter, GcapWriterStatusReporter>()
                    .AddSingleton<IGcapManifestPurger, GcapManifestPurger>()
                    .AddSingleton<IGcapMaintenanceRequestStore, GcapMaintenanceRequestStore>()

                    // The records of an insert-only feed's batch already stored (read only after the batch's write failed on a duplicate key):
                    .AddSingleton<IStoredFeedRecordIdReader, StoredFeedRecordIdReader>()

                    // Database Entity to Database Entity Mappers:
                    .AddTransient<IDbFaultData2DbEntityMetadata2EntityMapper, DbFaultData2DbEntityMetadata2EntityMapper>()
                    .AddTransient<IDbLogRecord2DbEntityMetadata2EntityMapper, DbLogRecord2DbEntityMetadata2EntityMapper>()
                    .AddTransient<IDbStatusData2DbEntityMetadata2EntityMapper, DbStatusData2DbEntityMetadata2EntityMapper>()
                    .AddTransient<IDbUpdDVIRDefectUpdate2DbFailDVIRDefectUpdateFailure2EntityMapper, DbUpdDVIRDefectUpdate2DbFailDVIRDefectUpdateFailure2EntityMapper>()

                    // Geotab object comparers:
                    .AddTransient<IGeotabDateTimeProviderComparer<LogRecord>, GeotabDateTimeProviderComparer<LogRecord>>()
                    .AddTransient<IGeotabDateTimeProviderComparer<StatusData>, GeotabDateTimeProviderComparer<StatusData>>()

                    // Geotab Object to Database Entity Mappers:
                    .AddTransient<IGeotabBinaryDataDbBinaryData2ObjectMapper, GeotabBinaryDataDbBinaryData2ObjectMapper>()
                    .AddTransient<IGeotabChargeEventDbStgChargeEvent2ObjectMapper, GeotabChargeEventDbStgChargeEvent2ObjectMapper>()
                    .AddTransient<IGeotabDeviceDbStgDevice2ObjectMapper, GeotabDeviceDbStgDevice2ObjectMapper>()
                    .AddTransient<IGeotabDeviceStatusInfoDbStgDeviceStatusInfo2ObjectMapper, GeotabDeviceStatusInfoDbStgDeviceStatusInfo2ObjectMapper>()
                    .AddTransient<IGeotabDiagnosticDbStgDiagnostic2ObjectMapper, GeotabDiagnosticDbStgDiagnostic2ObjectMapper>()
                    .AddTransient<IGeotabDriverChangeDbStgDriverChange2ObjectMapper, GeotabDriverChangeDbStgDriverChange2ObjectMapper>()
                    .AddTransient<IGeotabDutyStatusAvailabilityDbStgDutyStatusAvailability2ObjectMapper, GeotabDutyStatusAvailabilityDbStgDutyStatusAvailability2ObjectMapper>()
                    .AddTransient<IGeotabDutyStatusLogDbStgDutyStatusLog2ObjectMapper, GeotabDutyStatusLogDbStgDutyStatusLog2ObjectMapper>()
                    .AddTransient<IGeotabDVIRDefectDbStgDVIRDefect2ObjectMapper, GeotabDVIRDefectDbStgDVIRDefect2ObjectMapper>()
                    .AddTransient<IGeotabDVIRDefectRemarkDbStgDVIRDefectRemark2ObjectMapper, GeotabDVIRDefectRemarkDbStgDVIRDefectRemark2ObjectMapper>()
                    .AddTransient<IGeotabDVIRLogDbStgDVIRLog2ObjectMapper, GeotabDVIRLogDbStgDVIRLog2ObjectMapper>()
                    .AddTransient<IGeotabExceptionEventDbStgExceptionEvent2ObjectMapper, GeotabExceptionEventDbStgExceptionEvent2ObjectMapper>()
                    .AddTransient<IGeotabFuelAndEnergyUsedDbStgFuelAndEnergyUsed2ObjectMapper, GeotabFuelAndEnergyUsedDbStgFuelAndEnergyUsed2ObjectMapper>()
                    .AddTransient<IGeotabGroupDbStgGroup2ObjectMapper, GeotabGroupDbStgGroup2ObjectMapper>()
                    .AddTransient<IGeotabShipmentLogDbStgShipmentLog2ObjectMapper, GeotabShipmentLogDbStgShipmentLog2ObjectMapper>()
                    .AddTransient<IGeotabFaultDataDbFaultData2ObjectMapper, GeotabFaultDataDbFaultData2ObjectMapper>()
                    .AddTransient<IGeotabAuditDbAuditLog2ObjectMapper, GeotabAuditDbAuditLog2ObjectMapper>()
                    .AddTransient<IGeotabLogRecordDbLogRecord2ObjectMapper, GeotabLogRecordDbLogRecord2ObjectMapper>()
                    .AddTransient<IGeotabRuleDbStgRule2ObjectMapper, GeotabRuleDbStgRule2ObjectMapper>()
                    .AddTransient<IGeotabStatusDataDbStatusData2ObjectMapper, GeotabStatusDataDbStatusData2ObjectMapper>()
                    .AddTransient<IGeotabTripDbStgTrip2ObjectMapper, GeotabTripDbStgTrip2ObjectMapper>()
                    .AddTransient<IGeotabUserDbStgUser2ObjectMapper, GeotabUserDbStgUser2ObjectMapper>()
                    .AddTransient<IGeotabZoneDbStgZone2ObjectMapper, GeotabZoneDbStgZone2ObjectMapper>()
                    .AddTransient<IGeotabZoneTypeDbStgZoneType2ObjectMapper, GeotabZoneTypeDbStgZoneType2ObjectMapper>()

                    // Database Entity Persisters:
                    .AddTransient<IGenericEntityPersister<DbBinaryData2>, GenericEntityPersister<DbBinaryData2>>()
                    .AddTransient<IGenericEntityPersister<DbChargeEvent2>, GenericEntityPersister<DbChargeEvent2>>()
                    .AddTransient<IGenericEntityPersister<DbDBMaintenanceLog2>, GenericEntityPersister<DbDBMaintenanceLog2>>()
                    .AddTransient<IGenericEntityPersister<DbDevice2>, GenericEntityPersister<DbDevice2>>()
                    .AddTransient<IGenericEntityPersister<DbDeviceStatusInfo2>, GenericEntityPersister<DbDeviceStatusInfo2>>()
                    .AddTransient<IGenericEntityPersister<DbDiagnostic2>, GenericEntityPersister<DbDiagnostic2>>()
                    .AddTransient<IGenericEntityPersister<DbDiagnosticId2>, GenericEntityPersister<DbDiagnosticId2>>()
                    .AddTransient<IGenericEntityPersister<DbDriverChange2>, GenericEntityPersister<DbDriverChange2>>()
                    .AddTransient<IGenericEntityPersister<DbDutyStatusAvailability2>, GenericEntityPersister<DbDutyStatusAvailability2>>()
                    .AddTransient<IGenericEntityPersister<DbDutyStatusLog2>, GenericEntityPersister<DbDutyStatusLog2>>()
                    .AddTransient<IGenericEntityPersister<DbDVIRLog2>, GenericEntityPersister<DbDVIRLog2>>()
                    .AddTransient<IGenericEntityPersister<DbDVIRDefect2>, GenericEntityPersister<DbDVIRDefect2>>()
                    .AddTransient<IGenericEntityPersister<DbDVIRDefectRemark2>, GenericEntityPersister<DbDVIRDefectRemark2>>()
                    .AddTransient<IGenericEntityPersister<DbEntityMetadata2>, GenericEntityPersister<DbEntityMetadata2>>()
                    .AddTransient<IGenericEntityPersister<DbExceptionEvent2>, GenericEntityPersister<DbExceptionEvent2>>()
                    .AddTransient<IGenericEntityPersister<DbFailDVIRDefectUpdateFailure2>, GenericEntityPersister<DbFailDVIRDefectUpdateFailure2>>()
                    .AddTransient<IGenericEntityPersister<DbFuelAndEnergyUsed2>, GenericEntityPersister<DbFuelAndEnergyUsed2>>()
                    .AddTransient<IGenericEntityPersister<DbGroup2>, GenericEntityPersister<DbGroup2>>()
                    .AddTransient<IGenericEntityPersister<DbFaultData2>, GenericEntityPersister<DbFaultData2>>()
                    .AddTransient<IGenericEntityPersister<DbFaultDataLocation2>, GenericEntityPersister<DbFaultDataLocation2>>()
                    .AddTransient<IGenericEntityPersister<DbAuditLog2>, GenericEntityPersister<DbAuditLog2>>()
                    .AddTransient<IGenericEntityPersister<DbLogRecord2>, GenericEntityPersister<DbLogRecord2>>()
                    .AddTransient<IGenericEntityPersister<DbMyGeotabVersionInfo2>, GenericEntityPersister<DbMyGeotabVersionInfo2>>()
                    .AddTransient<IGenericEntityPersister<DbMyGeotabVersionInfo>, GenericEntityPersister<DbMyGeotabVersionInfo>>()
                    .AddTransient<IGenericEntityPersister<DbMyGeotabVersionInfo2>, GenericEntityPersister<DbMyGeotabVersionInfo2>>()
                    .AddSingleton<IGenericEntityPersister<DbOServiceTracking>, GenericEntityPersister<DbOServiceTracking>>()
                    .AddSingleton<IGenericEntityPersister<DbOServiceTracking2>, GenericEntityPersister<DbOServiceTracking2>>()
                    .AddTransient<IGenericEntityPersister<DbRule2>, GenericEntityPersister<DbRule2>>()
                    .AddTransient<IGenericEntityPersister<DbShipmentLog2>, GenericEntityPersister<DbShipmentLog2>>()
                    .AddTransient<IGenericEntityPersister<DbStatusData2>, GenericEntityPersister<DbStatusData2>>()
                    .AddTransient<IGenericEntityPersister<DbStatusDataLocation2>, GenericEntityPersister<DbStatusDataLocation2>>()
                    .AddTransient<IGenericEntityPersister<DbStgChargeEvent2>, GenericEntityPersister<DbStgChargeEvent2>>()
                    .AddTransient<IGenericEntityPersister<DbStgDevice2>, GenericEntityPersister<DbStgDevice2>>()
                    .AddTransient<IGenericEntityPersister<DbStgDeviceStatusInfo2>, GenericEntityPersister<DbStgDeviceStatusInfo2>>()
                    .AddTransient<IGenericEntityPersister<DbStgDiagnostic2>, GenericEntityPersister<DbStgDiagnostic2>>()
                    .AddTransient<IGenericEntityPersister<DbStgDriverChange2>, GenericEntityPersister<DbStgDriverChange2>>()
                    .AddTransient<IGenericEntityPersister<DbStgDutyStatusAvailability2>, GenericEntityPersister<DbStgDutyStatusAvailability2>>()
					.AddTransient<IGenericEntityPersister<DbStgDutyStatusLog2>, GenericEntityPersister<DbStgDutyStatusLog2>>()
                    .AddTransient<IGenericEntityPersister<DbStgDVIRLog2>, GenericEntityPersister<DbStgDVIRLog2>>()
                    .AddTransient<IGenericEntityPersister<DbStgDVIRDefect2>, GenericEntityPersister<DbStgDVIRDefect2>>()
                    .AddTransient<IGenericEntityPersister<DbStgDVIRDefectRemark2>, GenericEntityPersister<DbStgDVIRDefectRemark2>>()
                    .AddTransient<IGenericEntityPersister<DbStgExceptionEvent2>, GenericEntityPersister<DbStgExceptionEvent2>>()
                    .AddTransient<IGenericEntityPersister<DbStgFuelAndEnergyUsed2>, GenericEntityPersister<DbStgFuelAndEnergyUsed2>>()
                    .AddTransient<IGenericEntityPersister<DbStgGroup2>, GenericEntityPersister<DbStgGroup2>>()
                    .AddTransient<IGenericEntityPersister<DbStgRule2>, GenericEntityPersister<DbStgRule2>>()
                    .AddTransient<IGenericEntityPersister<DbStgShipmentLog2>, GenericEntityPersister<DbStgShipmentLog2>>()
                    .AddTransient<IGenericEntityPersister<DbStgTrip2>, GenericEntityPersister<DbStgTrip2>>()
                    .AddTransient<IGenericEntityPersister<DbStgUser2>, GenericEntityPersister<DbStgUser2>>()
                    .AddTransient<IGenericEntityPersister<DbStgZone2>, GenericEntityPersister<DbStgZone2>>()
                    .AddTransient<IGenericEntityPersister<DbStgZoneType2>, GenericEntityPersister<DbStgZoneType2>>()
                    .AddTransient<IGenericEntityPersister<DbTrip2>, GenericEntityPersister<DbTrip2>>()
                    .AddTransient<IGenericEntityPersister<DbUpdDVIRDefectUpdate2>, GenericEntityPersister<DbUpdDVIRDefectUpdate2>>()
                    .AddTransient<IGenericEntityPersister<DbUser2>, GenericEntityPersister<DbUser2>>()
                    .AddTransient<IGenericEntityPersister<DbZone2>, GenericEntityPersister<DbZone2>>()
                    .AddTransient<IGenericEntityPersister<DbZoneType2>, GenericEntityPersister<DbZoneType2>>()

                    // Database Object Caches:
                    .AddSingleton<AdapterGenericDbObjectCache<DbDevice2>>()
                    .AddSingleton<IGenericGenericDbObjectCache<DbDevice2, AdapterGenericDbObjectCache<DbDevice2>>, GenericGenericDbObjectCache<DbDevice2, AdapterGenericDbObjectCache<DbDevice2>>>()
                    .AddSingleton<AdapterGenericDbObjectCache<DbDiagnosticId2>>()
                    .AddSingleton<IGenericGenericDbObjectCache<DbDiagnosticId2, AdapterGenericDbObjectCache<DbDiagnosticId2>>, GenericGenericDbObjectCache<DbDiagnosticId2, AdapterGenericDbObjectCache<DbDiagnosticId2>>>()
                    .AddSingleton<AdapterGenericDbObjectCache<DbGroup2>>()
                    .AddSingleton<IGenericGenericDbObjectCache<DbGroup2, AdapterGenericDbObjectCache<DbGroup2>>, GenericGenericDbObjectCache<DbGroup2, AdapterGenericDbObjectCache<DbGroup2>>>()
                    .AddSingleton<AdapterGenericDbObjectCache<DbOServiceTracking>>()
                    .AddSingleton<IGenericGenericDbObjectCache<DbOServiceTracking, AdapterGenericDbObjectCache<DbOServiceTracking>>, GenericGenericDbObjectCache<DbOServiceTracking, AdapterGenericDbObjectCache<DbOServiceTracking>>>()
                    .AddSingleton<AdapterGenericDbObjectCache<DbOServiceTracking2>>()
                    .AddSingleton<IGenericGenericDbObjectCache<DbOServiceTracking2, AdapterGenericDbObjectCache<DbOServiceTracking2>>, GenericGenericDbObjectCache<DbOServiceTracking2, AdapterGenericDbObjectCache<DbOServiceTracking2>>>()
                    .AddSingleton<AdapterGenericDbObjectCache<DbRule2>>()
                    .AddSingleton<IGenericGenericDbObjectCache<DbRule2, AdapterGenericDbObjectCache<DbRule2>>, GenericGenericDbObjectCache<DbRule2, AdapterGenericDbObjectCache<DbRule2>>>()
                    .AddSingleton<AdapterGenericDbObjectCache<DbUser2>>()
                    .AddSingleton<IGenericGenericDbObjectCache<DbUser2, AdapterGenericDbObjectCache<DbUser2>>, GenericGenericDbObjectCache<DbUser2, AdapterGenericDbObjectCache<DbUser2>>>()
                    .AddSingleton<AdapterGenericDbObjectCache<DbZone2>>()
                    .AddSingleton<IGenericGenericDbObjectCache<DbZone2, AdapterGenericDbObjectCache<DbZone2>>, GenericGenericDbObjectCache<DbZone2, AdapterGenericDbObjectCache<DbZone2>>>()
                    .AddSingleton<AdapterGenericDbObjectCache<DbZoneType2>>()
                    .AddSingleton<IGenericGenericDbObjectCache<DbZoneType2, AdapterGenericDbObjectCache<DbZoneType2>>, GenericGenericDbObjectCache<DbZoneType2, AdapterGenericDbObjectCache<DbZoneType2>>>()

                    // Database Id and Object Caches:
                    .AddSingleton<IGenericGeotabGUIDCacheableDbObjectCache2<DbDiagnosticId2, AdapterDatabaseUnitOfWorkContext>, GenericGeotabGUIDCacheableDbObjectCache2<DbDiagnosticId2, AdapterDatabaseUnitOfWorkContext>>()
                    .AddSingleton<IGenericGeotabGUIDCacheableDbObjectCache2<DbDiagnostic2, AdapterDatabaseUnitOfWorkContext>, GenericGeotabGUIDCacheableDbObjectCache2<DbDiagnostic2, AdapterDatabaseUnitOfWorkContext>>()

                    // Geotab Object Cachers:
                    .AddSingleton<IGenericGeotabObjectCacher<Controller>, GenericGeotabObjectCacher<Controller>>()
                    .AddSingleton<IGenericGeotabObjectCacher<Device>, GenericGeotabObjectCacher<Device>>()
                    .AddSingleton<IGenericGeotabObjectCacher<Diagnostic>, GenericGeotabObjectCacher<Diagnostic>>()
                    .AddSingleton<IGenericGeotabObjectCacher<FailureMode>, GenericGeotabObjectCacher<FailureMode>>()
                    .AddSingleton<IGenericGeotabObjectCacher<Group>, GenericGeotabObjectCacher<Group>>()
                    .AddSingleton<IGenericGeotabObjectCacher<Rule>, GenericGeotabObjectCacher<Rule>>()
                    .AddSingleton<IGenericGeotabObjectCacher<UnitOfMeasure>, GenericGeotabObjectCacher<UnitOfMeasure>>()
                    .AddSingleton<IGenericGeotabObjectCacher<User>, GenericGeotabObjectCacher<User>>()
                    .AddSingleton<IGenericGeotabObjectCacher<Zone>, GenericGeotabObjectCacher<Zone>>()
                    .AddSingleton<IGenericGeotabObjectCacher<ZoneType>, GenericGeotabObjectCacher<ZoneType>>()

                    // Geotab Object Feeders:
                    .AddSingleton<IGenericGeotabObjectFeeder<Audit>, GenericGeotabObjectFeeder<Audit>>()
                    .AddSingleton<IGenericGeotabObjectFeeder<Geotab.Checkmate.ObjectModel.BinaryData>, GenericGeotabObjectFeeder<Geotab.Checkmate.ObjectModel.BinaryData>>()
                    .AddSingleton<IGenericGeotabObjectFeeder<ChargeEvent>, GenericGeotabObjectFeeder<ChargeEvent>>()
                    .AddSingleton<IGenericGeotabObjectFeeder<DebugData>, GenericGeotabObjectFeeder<DebugData>>()
                    .AddSingleton<IGenericGeotabObjectFeeder<DeviceStatusInfo>, GenericGeotabObjectFeeder<DeviceStatusInfo>>()
                    .AddSingleton<IGenericGeotabObjectFeeder<DriverChange>, GenericGeotabObjectFeeder<DriverChange>>()
					.AddSingleton<IGenericGeotabObjectFeeder<DutyStatusLog>, GenericGeotabObjectFeeder<DutyStatusLog>>()
                    .AddSingleton<IGenericGeotabObjectFeeder<DVIRLog>, GenericGeotabObjectFeeder<DVIRLog>>()
                    .AddSingleton<IGenericGeotabObjectFeeder<ExceptionEvent>, GenericGeotabObjectFeeder<ExceptionEvent>>()
                    .AddSingleton<IGenericGeotabObjectFeeder<FaultData>, GenericGeotabObjectFeeder<FaultData>>()
                    .AddSingleton<IGenericGeotabObjectFeeder<FuelAndEnergyUsed>, GenericGeotabObjectFeeder<FuelAndEnergyUsed>>()
                    .AddSingleton<IGenericGeotabObjectFeeder<LogRecord>, GenericGeotabObjectFeeder<LogRecord>>()
                    .AddSingleton<IGenericGeotabObjectFeeder<ShipmentLog>, GenericGeotabObjectFeeder<ShipmentLog>>()
                    .AddSingleton<IGenericGeotabObjectFeeder<StatusData>, GenericGeotabObjectFeeder<StatusData>>()
                    .AddSingleton<IGenericGeotabObjectFeeder<Trip>, GenericGeotabObjectFeeder<Trip>>()

                    // Geotab Object Filterers:
                    .AddSingleton<IGenericGeotabObjectFiltererBase<Device>, GenericGeotabObjectFiltererBase<Device>>()
                    .AddSingleton<IGeotabDeviceFilterer, GeotabDeviceFilterer>()
                    .AddSingleton<IGenericGeotabObjectFiltererBase<Diagnostic>, GenericGeotabObjectFiltererBase<Diagnostic>>()
                    .AddSingleton<IGeotabDiagnosticFilterer, GeotabDiagnosticFilterer>()
                    .AddSingleton<IGeotabZoneStopFilterer, GeotabZoneStopFilterer>()
                    .AddSingleton<IMinimumIntervalSampler<LogRecord>, MinimumIntervalSampler<LogRecord>>()
                    .AddSingleton<IMinimumIntervalSampler<StatusData>, MinimumIntervalSampler<StatusData>>()

                    // Geotab Object Hydrators:
                    .AddSingleton<IGenericGeotabObjectHydrator<Controller>, GenericGeotabObjectHydrator<Controller>>()
                    .AddSingleton<IGenericGeotabObjectHydrator<Device>, GenericGeotabObjectHydrator<Device>>()
                    .AddSingleton<IGenericGeotabObjectHydrator<Diagnostic>, GenericGeotabObjectHydrator<Diagnostic>>()
                    .AddSingleton<IGenericGeotabObjectHydrator<FailureMode>, GenericGeotabObjectHydrator<FailureMode>>()
                    ;

                // Resolve IAdapterConfiguration early to use it for conditional service registration. Resolving it and the database connection info (which validates DatabaseProviderType but doesn't connect) while the host is being built also keeps a configuration error failing here, before the service starts: a restart wouldn't fix it.
                var serviceProvider = services.BuildServiceProvider();
                var adapterConfig = serviceProvider.GetRequiredService<IAdapterConfiguration>();
                serviceProvider.GetRequiredService<IAdapterDatabaseConnectionInfoContainer>();

                // Run the DatabaseValidator to ensure the adapter database version is correct. It runs when the host starts its lifetime (for a Windows service, once the service manager has handed it its start request), so that a failure ends a service the service manager treats as started, which service recovery restarts; and before the host creates any hosted service (see StartupCheckHostLifetime).
                services.AddStartupCheck(sp =>
                {
                    sp.GetRequiredService<IDatabaseValidator>().ValidateDatabaseVersion();

                    // With the batch manifest switched on, check the Cloud Analytics Publisher's schema (gcap) too: its version, the objects and columns the adapter uses, and the adapter's rights on them. Any failure refuses the start. With the switch off, nothing touches gcap.
                    if (sp.GetRequiredService<IAdapterConfiguration>().EnableBatchManifest == true)
                    {
                        sp.GetRequiredService<IGcapDatabaseValidator>().ValidateDatabaseVersion();
                        sp.GetRequiredService<IGcapStartupChecker>().CheckObjectsAndRights();
                    }
                });

                // Configure options for the services. This is necessary because the services are registered as hosted services and the options are used to determine whether the individual services should pause for database maintenance windows wherein operations such as reindexing could potentially cause exceptions.
                var serviceNames = StateMachineServiceNames;

                // Register the ServiceOprionsProvider.
                services.AddSingleton<IServiceOptionsProvider, ServiceOptionsProvider>();

                // Register the service names in the ServiceOptionsProvider. All services should be tracked (even if they don't need to e paused for database maintenance) so that it is possible to know when they have all been loaded on startup before initiating any database maintenance.
                services.AddSingleton<IServiceOptionsProvider>(sp =>
                {
                    // Resolve the required IOptionsMonitor<ServiceOptions> from the service provider.
                    var optionsMonitor = sp.GetRequiredService<IOptionsMonitor<ServiceOptions>>();

                    // Create an instance of ServiceOptionsProvider with the resolved dependency.
                    var serviceOptionsProvider = new ServiceOptionsProvider(optionsMonitor);

                    // Track all service names.
                    foreach (var serviceName in serviceNames)
                    {
                        serviceOptionsProvider.TrackService(serviceName);
                    }

                    return serviceOptionsProvider;
                });

                // Configure the ServiceOptions for each service.
                foreach (var serviceName in serviceNames)
                {
                    services.Configure<ServiceOptions>(serviceName, options =>
                    {
                        options.ServiceName = serviceName;

                        // Database maintenance doesn't wait for the services on the line below to pause. They do use the adapter database, but lightly: Orchestrator2 records the MyGeotab version information and checks that the database can be reached, and ControllerProcessor2 and UnitOfMeasureProcessor2, which keep their objects in memory and write no data table, write only their own OServiceTracking2 row; the two processors also wait, before each update, for any maintenance in progress to end. Every other service pauses for database maintenance, and maintenance waits for it to.
                        if (serviceName == nameof(Orchestrator2) || serviceName == nameof(ControllerProcessor2) || serviceName == nameof(UnitOfMeasureProcessor2))
                        {
                            options.PauseForDatabaseMaintenance = false;
                        }
                        else
                        {
                            options.PauseForDatabaseMaintenance = true;
                        }
                    });
                }

                // Register the StateMachine
                services.AddSingleton<IStateMachine2<DbMyGeotabVersionInfo2>>(sp =>
                {
                    var serviceOptionsProvider = sp.GetRequiredService<IServiceOptionsProvider>();

                    // Get all service names from configured ServiceOptions.
                    var serviceNames = serviceOptionsProvider.GetAllServiceNames();

                    // Retrieve all configured ServiceOptions using the service names.
                    var serviceOptions = serviceOptionsProvider.GetAllServiceOptions(serviceNames);

                    var adapterConfiguration = sp.GetRequiredService<IAdapterConfiguration>();
                    var myGeotabAPIHelper = sp.GetRequiredService<IMyGeotabAPIHelper>();

                    // Pass the service options and other dependencies to the StateMachine constructor.
                    return new StateMachine2<DbMyGeotabVersionInfo2>(adapterConfiguration, myGeotabAPIHelper, serviceOptions);
                });

                // Register the stop signal that every service shares, so that a stop cancels them all at once rather than one at a time as the host stops them (see IAdapterStopTokens).
                services
                .AddSingleton<AdapterStopTokens>()
                .AddSingleton<IAdapterStopTokens>(sp => sp.GetRequiredService<AdapterStopTokens>());

                // Register the services. ServiceFailureProcessTerminator goes first: when a service's failure stops the adapter, it ends the process with an error once every service has stopped, so that a service manager restarts it (see its remarks). AdapterStopSignaller, which sends the shared stop signal, comes after it and before every service (see its remarks).
                services
                .AddHostedService<ServiceFailureProcessTerminator>()
                .AddHostedService<AdapterStopSignaller>();

                // With the batch manifest switched on, keep this copy's writer status rows in the Cloud Analytics Publisher's schema current. Registered before the other services, so
                // that it starts before them and stops after all of them, when it marks the rows stopped.
                if (adapterConfig.EnableBatchManifest == true)
                {
                    services.AddHostedService<GcapWriterHeartbeatService>();
                }

                services
                .AddHostedService<Orchestrator2>()
                .AddHostedService<DatabaseMaintenanceService2>()
                .AddHostedService<AuditLogProcessor2>()
                .AddHostedService<BinaryDataProcessor2>()
                .AddHostedService<ChargeEventProcessor2>()
                .AddHostedService<ControllerProcessor2>()
                .AddHostedService<DeviceProcessor2>()
                .AddHostedService<DeviceStatusInfoProcessor2>()
                .AddHostedService<DiagnosticProcessor2>()
                .AddHostedService<DriverChangeProcessor2>()
                .AddHostedService<DutyStatusAvailabilityProcessor2>()
                .AddHostedService<DutyStatusLogProcessor2>()
                .AddHostedService<DVIRLogManipulator2>()
                .AddHostedService<DVIRLogProcessor2>()
                .AddHostedService<ExceptionEventProcessor2>()
                .AddHostedService<FailureModeProcessor2>()
                .AddHostedService<FaultDataLocationService2>()
                .AddHostedService<FaultDataProcessor2>()
                .AddHostedService<FuelAndEnergyUsedProcessor2>()
                .AddHostedService<GroupProcessor2>()
                .AddHostedService<LogRecordProcessor2>()
                .AddHostedService<RuleProcessor2>()
                .AddHostedService<ShipmentLogProcessor2>()
                .AddHostedService<StatusDataLocationService2>()
                .AddHostedService<StatusDataProcessor2>()
                .AddHostedService<TripProcessor2>()
                .AddHostedService<UnitOfMeasureProcessor2>()
                .AddHostedService<UserProcessor2>()
                .AddHostedService<ZoneProcessor2>()
                .AddHostedService<ZoneTypeProcessor2>()
                ;

                // Register a BackgroundServiceAwaiter for each service.
                services
                .AddSingleton<IBackgroundServiceAwaiter<Orchestrator2>, BackgroundServiceAwaiter<Orchestrator2>>()
                .AddSingleton<IBackgroundServiceAwaiter<DatabaseMaintenanceService2>, BackgroundServiceAwaiter<DatabaseMaintenanceService2>>()
                .AddSingleton<IBackgroundServiceAwaiter<AuditLogProcessor2>, BackgroundServiceAwaiter<AuditLogProcessor2>>()
                .AddSingleton<IBackgroundServiceAwaiter<BinaryDataProcessor2>, BackgroundServiceAwaiter<BinaryDataProcessor2>>()
                .AddSingleton<IBackgroundServiceAwaiter<ChargeEventProcessor2>, BackgroundServiceAwaiter<ChargeEventProcessor2>>()
                .AddSingleton<IBackgroundServiceAwaiter<ControllerProcessor2>, BackgroundServiceAwaiter<ControllerProcessor2>>()
                .AddSingleton<IBackgroundServiceAwaiter<DeviceProcessor2>, BackgroundServiceAwaiter<DeviceProcessor2>>()
                .AddSingleton<IBackgroundServiceAwaiter<DeviceStatusInfoProcessor2>, BackgroundServiceAwaiter<DeviceStatusInfoProcessor2>>()
                .AddSingleton<IBackgroundServiceAwaiter<DiagnosticProcessor2>, BackgroundServiceAwaiter<DiagnosticProcessor2>>()
                .AddSingleton<IBackgroundServiceAwaiter<DriverChangeProcessor2>, BackgroundServiceAwaiter<DriverChangeProcessor2>>()
                .AddSingleton<IBackgroundServiceAwaiter<DutyStatusAvailabilityProcessor2>, BackgroundServiceAwaiter<DutyStatusAvailabilityProcessor2>>()
                .AddSingleton<IBackgroundServiceAwaiter<DutyStatusLogProcessor2>, BackgroundServiceAwaiter<DutyStatusLogProcessor2>>()
                .AddSingleton<IBackgroundServiceAwaiter<DVIRLogManipulator2>, BackgroundServiceAwaiter<DVIRLogManipulator2>>()
                .AddSingleton<IBackgroundServiceAwaiter<DVIRLogProcessor2>, BackgroundServiceAwaiter<DVIRLogProcessor2>>()
                .AddSingleton<IBackgroundServiceAwaiter<ExceptionEventProcessor2>, BackgroundServiceAwaiter<ExceptionEventProcessor2>>()
                .AddSingleton<IBackgroundServiceAwaiter<FailureModeProcessor2>, BackgroundServiceAwaiter<FailureModeProcessor2>>()
                .AddSingleton<IBackgroundServiceAwaiter<FaultDataLocationService2>, BackgroundServiceAwaiter<FaultDataLocationService2>>()
                .AddSingleton<IBackgroundServiceAwaiter<FaultDataProcessor2>, BackgroundServiceAwaiter<FaultDataProcessor2>>()
                .AddSingleton<IBackgroundServiceAwaiter<FuelAndEnergyUsedProcessor2>, BackgroundServiceAwaiter<FuelAndEnergyUsedProcessor2>>()
                .AddSingleton<IBackgroundServiceAwaiter<GroupProcessor2>, BackgroundServiceAwaiter<GroupProcessor2>>()
                .AddSingleton<IBackgroundServiceAwaiter<LogRecordProcessor2>, BackgroundServiceAwaiter<LogRecordProcessor2>>()
                .AddSingleton<IBackgroundServiceAwaiter<RuleProcessor2>, BackgroundServiceAwaiter<RuleProcessor2>>()
                .AddSingleton<IBackgroundServiceAwaiter<ShipmentLogProcessor2>, BackgroundServiceAwaiter<ShipmentLogProcessor2>>()
                .AddSingleton<IBackgroundServiceAwaiter<StatusDataLocationService2>, BackgroundServiceAwaiter<StatusDataLocationService2>>()
                .AddSingleton<IBackgroundServiceAwaiter<StatusDataProcessor2>, BackgroundServiceAwaiter<StatusDataProcessor2>>()
                .AddSingleton<IBackgroundServiceAwaiter<TripProcessor2>, BackgroundServiceAwaiter<TripProcessor2>>()
                .AddSingleton<IBackgroundServiceAwaiter<UnitOfMeasureProcessor2>, BackgroundServiceAwaiter<UnitOfMeasureProcessor2>>()
                .AddSingleton<IBackgroundServiceAwaiter<UserProcessor2>, BackgroundServiceAwaiter<UserProcessor2>>()
                .AddSingleton<IBackgroundServiceAwaiter<ZoneProcessor2>, BackgroundServiceAwaiter<ZoneProcessor2>>()
                .AddSingleton<IBackgroundServiceAwaiter<ZoneTypeProcessor2>, BackgroundServiceAwaiter<ZoneTypeProcessor2>>()
                ;
            });

            return hostBuilder;
        }
    }
}