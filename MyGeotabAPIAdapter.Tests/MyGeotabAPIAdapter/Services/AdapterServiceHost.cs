using Geotab.Checkmate;
using Geotab.Checkmate.ObjectModel;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.DataEnhancement;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.Caches;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.EntityPersisters;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Geospatial;
using MyGeotabAPIAdapter.Helpers;
using MyGeotabAPIAdapter.Logging;
using MyGeotabAPIAdapter.MyGeotabAPI;
using MyGeotabAPIAdapter.Services;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The adapter's services, run for real on a scratch database: each built from the adapter's own classes, as its
    /// dependency registrations build it, with the shipped configuration file under the test's settings, but for what
    /// reaches MyGeotab (the feeders and the API helper), the state machine and the environment. Each service is started
    /// through its own <see cref="BackgroundService.StartAsync"/> and then run one iteration at a time: its awaiter holds
    /// it at the top of its loop until <see cref="RunningService{T}.StepAsync"/> lets one iteration through.
    /// </summary>
    sealed class AdapterServiceHost : IAsyncDisposable
    {
        /// <summary>
        /// The machine name the services run as, in their tracking rows and their writer status rows, unless the host is
        /// created for another machine.
        /// </summary>
        public const string MachineName = "gcap-convergence-host";

        const string ShippedAppSettingsFileName = "appsettings.json";

        // The shipped file confines Level 2 maintenance to a nightly window, so with it alone whether Level 2 runs on the
        // host would depend on the time of day the test runs. These put Level 2 back on a schedule that holds at any hour -
        // no window, due at once at start - beneath the test's own settings, which can still set either.
        static readonly IReadOnlyDictionary<string, string> Level2ScheduleForAnyTimeOfDay = new Dictionary<string, string>
        {
            ["DatabaseSettings:EnableLevel2DatabaseMaintenanceWindow"] = "false",
            ["DatabaseSettings:Level2DatabaseMaintenanceIntervalMinutes"] = "60",
        };

        // A copy of the adapter's services that the Cloud Analytics Publisher's start-up condition covers (the 22 that
        // write the batch manifest, then the maintenance service), and the two others that write published tables.
        static readonly Type[] AdapterServices =
        [
            typeof(DatabaseMaintenanceService2), typeof(AuditLogProcessor2), typeof(BinaryDataProcessor2), typeof(ChargeEventProcessor2), typeof(DeviceProcessor2),
            typeof(DeviceStatusInfoProcessor2), typeof(DiagnosticProcessor2), typeof(DriverChangeProcessor2), typeof(DutyStatusAvailabilityProcessor2),
            typeof(DutyStatusLogProcessor2), typeof(DVIRLogProcessor2), typeof(ExceptionEventProcessor2), typeof(FaultDataLocationService2), typeof(FaultDataProcessor2),
            typeof(FuelAndEnergyUsedProcessor2), typeof(GroupProcessor2), typeof(LogRecordProcessor2), typeof(RuleProcessor2), typeof(ShipmentLogProcessor2),
            typeof(StatusDataLocationService2), typeof(StatusDataProcessor2), typeof(TripProcessor2), typeof(UserProcessor2), typeof(ZoneProcessor2), typeof(ZoneTypeProcessor2),
        ];

        readonly ServiceProvider provider;
        readonly List<IAsyncDisposable> started = [];
        readonly Dictionary<Type, object> running = [];
        bool disposed;

        AdapterServiceHost(ServiceProvider provider, List<Defect> defectLists, Dictionary<Id, DutyStatusAvailability> dutyStatusAvailabilities)
        {
            this.provider = provider;
            DefectLists = defectLists;
            DutyStatusAvailabilities = dutyStatusAvailabilities;
        }

        /// <summary>
        /// Each driver's duty status availability, as MyGeotab returns it to the duty status availability service, which
        /// asks for each recently active driver in one multi-call.
        /// </summary>
        public Dictionary<Id, DutyStatusAvailability> DutyStatusAvailabilities { get; }

        /// <summary>
        /// The defect lists MyGeotab returns to the DVIR log service, which reads them in its first iteration and then at
        /// its cache's refresh interval: the test fills it before that iteration.
        /// </summary>
        public List<Defect> DefectLists { get; }

        /// <summary>
        /// The exceptions the services handed the state machine, from every service, in order.
        /// </summary>
        public IReadOnlyList<Exception> HandledExceptions => StateMachine.HandledExceptions;

        /// <summary>
        /// The batch manifest's safety net, as the maintenance service runs it: for a test to run it at a time of its
        /// choosing.
        /// </summary>
        public IGcapManifestPurger ManifestPurger => provider.GetRequiredService<IGcapManifestPurger>();

        /// <summary>
        /// How long a step may take before it fails, for the services started after it is set: a minute, unless a test
        /// writes batches large enough to need longer.
        /// </summary>
        public TimeSpan StepTimeout { get; set; } = TimeSpan.FromSeconds(60);

        RecordingStateMachine StateMachine => (RecordingStateMachine)provider.GetRequiredService<IStateMachine2<DbMyGeotabVersionInfo2>>();

        /// <summary>
        /// Builds the services' collaborators on the database <paramref name="connectionInfo"/> names, with
        /// <paramref name="settings"/> over the adapter's shipped configuration file, as a copy of the adapter on
        /// <paramref name="machineName"/>. <paramref name="configure"/>, if given, is called with the registrations and the
        /// API helper's mock after every stand-in and mapper is registered, just before the provider is built: a test can
        /// register one of the adapter's own classes in a stand-in's place (the last registration of a service wins, and a
        /// closed generic one comes before the open generic stand-in) and set up what the API helper returns.
        /// </summary>
        public static AdapterServiceHost Create(IAdapterDatabaseConnectionInfoContainer connectionInfo, IReadOnlyDictionary<string, string> settings, string machineName = MachineName, Action<IServiceCollection, Mock<IMyGeotabAPIHelper>> configure = null)
        {
            var services = new ServiceCollection();
            var configuration = BuildConfiguration(settings);
            // MyGeotab's calls the services make outside the feeders and cachers: the DVIR log service's defect lists, and
            // the duty status availability service's multi-call, one Get per driver, each answered with that driver's.
            var defectLists = new List<Defect>();
            var dutyStatusAvailabilities = new Dictionary<Id, DutyStatusAvailability>();
            var api = new Mock<IApi>();
            api.Setup(myGeotab => myGeotab.MultiCallAsync(It.IsAny<object[]>())).ReturnsAsync((object[] calls) => calls.Select(call =>
            {
                var arguments = ((object[])call)[2];
                var search = (DutyStatusAvailabilitySearch)arguments.GetType().GetProperty("search").GetValue(arguments);
                return (object)(dutyStatusAvailabilities.TryGetValue(search.UserSearch.Id, out var availability) ? new List<DutyStatusAvailability> { availability } : new List<DutyStatusAvailability>());
            }).ToList());
            var apiHelper = new Mock<IMyGeotabAPIHelper>();
            apiHelper.Setup(helper => helper.GetAsync<Defect>(It.IsAny<Search>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => defectLists);
            apiHelper.Setup(helper => helper.MyGeotabAPI).Returns(api.Object);
            services
                .AddSingleton<IAdapterConfiguration>(new AdapterConfiguration(new ConfigurationHelper(configuration)))
                .AddSingleton(connectionInfo)
                .AddTransient<AdapterDatabaseUnitOfWorkContext>()
                .AddTransient<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>, GenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>()
                .AddTransient<IDateTimeHelper, DateTimeHelper>()
                .AddTransient<IEntityPersistenceLogger, EntityPersistenceLogger>()
                .AddTransient<IExceptionHelper, ExceptionHelper>()
                .AddTransient<IGeospatialHelper>(serviceProvider => new GeospatialHelper(serviceProvider.GetRequiredService<IExceptionHelper>()))
                .AddTransient<IGeotabIdConverter, GeotabIdConverter>()
                .AddTransient<ILocationInterpolator, LocationInterpolator>()
                .AddTransient<IMessageLogger, MessageLogger>()
                .AddTransient<IStringHelper, StringHelper>()
                .AddSingleton<IAdapterDatabaseObjectNames, AdapterDatabaseObjectNames>()
                .AddSingleton<IAdapterEnvironment<DbOServiceTracking2>>(new HostEnvironment(machineName))
                // The adapter's stop signal, which the services and the tracker take; never signalled here.
                .AddSingleton<IAdapterStopTokens, AdapterStopTokens>()
                .AddSingleton<IServiceTracker<DbOServiceTracking2>, ServiceTracker<DbOServiceTracking2>>()
                .AddSingleton<IExceptionEventRuleIdResolver, ExceptionEventRuleIdResolver>()
                .AddSingleton<IGcapManifestWriter, GcapManifestWriter>()
                .AddSingleton<IGcapBatchManifestRecorder, GcapBatchManifestRecorder>()
                .AddSingleton<IStoredFeedRecordIdReader, StoredFeedRecordIdReader>()
                .AddSingleton<IGcapWriterStatusStore, GcapWriterStatusStore>()
                .AddSingleton<IGcapWriterStatusReporter, GcapWriterStatusReporter>()
                .AddSingleton<IGcapManifestPurger, GcapManifestPurger>()
                .AddSingleton<IGcapMaintenanceRequestStore, GcapMaintenanceRequestStore>()
                .AddTransient(typeof(IGenericEntityPersister<>), typeof(GenericEntityPersister<>))
                .AddTransient<DbDevice2>()
                .AddTransient<DbDiagnostic2>()
                .AddTransient<DbDiagnosticId2>()
                .AddTransient<DbGroup2>()
                .AddTransient<DbOServiceTracking2>()
                .AddTransient<DbRule2>()
                .AddTransient<DbUser2>()
                .AddTransient<DbZone2>()
                .AddTransient<DbZoneType2>()
                .AddSingleton(typeof(AdapterGenericDbObjectCache<>))
                .AddSingleton(typeof(IGenericGenericDbObjectCache<,>), typeof(GenericGenericDbObjectCache<,>))
                .AddSingleton(typeof(IGenericGeotabGUIDCacheableDbObjectCache2<,>), typeof(GenericGeotabGUIDCacheableDbObjectCache2<,>))

                // The stand-ins: no MyGeotab, a state machine that records, and awaiters that step.
                .AddSingleton<IStateMachine2<DbMyGeotabVersionInfo2>, RecordingStateMachine>()
                .AddSingleton(typeof(IBackgroundServiceAwaiter<>), typeof(SteppingAwaiter<>))
                .AddSingleton(typeof(IGenericGeotabObjectFeeder<>), typeof(QueuedBatchFeeder<>))
                .AddSingleton(typeof(IGenericGeotabObjectCacher<>), typeof(StagedObjectCacher<>))
                .AddSingleton(typeof(IGenericGeotabObjectHydrator<>), typeof(PassThroughHydrator<>))
                .AddSingleton<IGeotabDeviceFilterer>(new FixedDeviceFilterer(true))
                .AddSingleton<IGeotabDiagnosticFilterer, KeepAllDiagnosticFilterer>()
                // The adapter's own: with the shipped TrackZoneStops, it keeps every exception event.
                .AddSingleton<IGeotabZoneStopFilterer, GeotabZoneStopFilterer>()
                .AddSingleton<IUnknownDiagnosticIdTracker, UnknownDiagnosticIdTracker>()
                .AddSingleton(typeof(IMinimumIntervalSampler<>), typeof(KeepAllSampler<>))
                .AddSingleton(apiHelper.Object);

            // The mappers, each by the interface named after it.
            foreach (var marker in new[] { typeof(global::MyGeotabAPIAdapter.GeotabObjectMappers.GeotabLogRecordDbLogRecord2ObjectMapper), typeof(global::MyGeotabAPIAdapter.Database.EntityMappers.DbLogRecord2DbEntityMetadata2EntityMapper) })
            {
                foreach (var type in marker.Assembly.GetTypes().Where(type => type.Namespace == marker.Namespace && type.IsClass && type.IsAbstract == false && type.IsGenericTypeDefinition == false))
                {
                    var named = type.GetInterfaces().FirstOrDefault(contract => contract.Name == "I" + type.Name);
                    if (named != null)
                    {
                        services.AddTransient(named, type);
                    }
                }
            }
            configure?.Invoke(services, apiHelper);
            return new AdapterServiceHost(services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = false, ValidateScopes = false }), defectLists, dutyStatusAvailabilities);
        }

        /// <summary>
        /// The feeder the services of <typeparamref name="T"/> are fed from.
        /// </summary>
        public QueuedBatchFeeder<T> Feeder<T>() where T : class, IEntity => (QueuedBatchFeeder<T>)provider.GetRequiredService<IGenericGeotabObjectFeeder<T>>();

        /// <summary>
        /// The cacher the reference service of <typeparamref name="T"/> reads its objects from.
        /// </summary>
        public StagedObjectCacher<T> Cacher<T>() where T : Entity => (StagedObjectCacher<T>)provider.GetRequiredService<IGenericGeotabObjectCacher<T>>();

        /// <summary>
        /// The <typeparamref name="T"/> the services are given: for a test that registered one of the adapter's own classes
        /// in a stand-in's place, through <see cref="Create"/>'s configure, to look at it.
        /// </summary>
        public T Resolve<T>() where T : class => provider.GetRequiredService<T>();

        /// <summary>
        /// Starts every service, as a copy of the adapter does, each through its own <see cref="BackgroundService.StartAsync"/>:
        /// each records its writer status and refreshes its tracking row, and the ones the settings enable start their loops,
        /// held at the top until stepped.
        /// </summary>
        public async Task StartAdapterAsync()
        {
            var start = typeof(AdapterServiceHost).GetMethod(nameof(StartServiceAsync), BindingFlags.Instance | BindingFlags.NonPublic);
            foreach (var type in AdapterServices)
            {
                await (Task)start.MakeGenericMethod(type).Invoke(this, null);
            }
        }

        /// <summary>
        /// The started <typeparamref name="T"/>.
        /// </summary>
        public RunningService<T> Service<T>() where T : BackgroundService => (RunningService<T>)running[typeof(T)];

        async Task StartServiceAsync<T>() where T : BackgroundService
        {
            var service = ActivatorUtilities.CreateInstance<T>(provider);
            var awaiter = (SteppingAwaiter<T>)provider.GetRequiredService<IBackgroundServiceAwaiter<T>>();
            await service.StartAsync(TestContext.Current.CancellationToken);
            var runningService = new RunningService<T>(service, awaiter, StateMachine, StepTimeout);
            started.Add(runningService);
            running[typeof(T)] = runningService;
        }

        /// <summary>
        /// Stops the services, then marks this copy's writer status rows stopped, as the adapter's writer heartbeat service
        /// does when the adapter stops cleanly, and disposes the host. Disposed without it, the host stops as a crashed copy
        /// would: its rows keep their last heartbeat and record no stop.
        /// </summary>
        public async Task StopCleanlyAsync()
        {
            await StopServicesAsync();
            await provider.GetRequiredService<IGcapWriterStatusReporter>().MarkStoppedAsync();
            await DisposeAsync();
        }

        async Task StopServicesAsync()
        {
            foreach (var running in Enumerable.Reverse(started))
            {
                await running.DisposeAsync();
            }
            started.Clear();
        }

        public async ValueTask DisposeAsync()
        {
            if (disposed)
            {
                return;
            }
            disposed = true;
            await StopServicesAsync();
            await provider.DisposeAsync();
        }

        // The file provider behind AddJsonFile refuses a path that climbs out of its base path, so the base path is the
        // adapter project's folder, found by walking up from the output directory to the test project's.
        static IConfiguration BuildConfiguration(IReadOnlyDictionary<string, string> settings)
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory != null && File.Exists(Path.Combine(directory.FullName, "MyGeotabAPIAdapter.Tests.csproj")) == false)
            {
                directory = directory.Parent;
            }
            var testProjectPath = directory?.FullName ?? throw new InvalidOperationException($"No folder containing MyGeotabAPIAdapter.Tests.csproj was found above '{AppContext.BaseDirectory}'.");
            return new ConfigurationBuilder()
                .SetBasePath(Path.GetFullPath(Path.Combine(testProjectPath, "..", "MyGeotabAPIAdapter")))
                .AddJsonFile(ShippedAppSettingsFileName)
                .AddInMemoryCollection(Level2ScheduleForAnyTimeOfDay)
                .AddInMemoryCollection(settings.Select(setting => new KeyValuePair<string, string>(setting.Key, setting.Value)))
                .Build();
        }

        /// <summary>
        /// The adapter's environment on the host: its machine name, the adapter assembly's name and version, and no
        /// validation against other copies' tracking rows.
        /// </summary>
        sealed class HostEnvironment : IAdapterEnvironment<DbOServiceTracking2>
        {
            public HostEnvironment(string machineName)
            {
                AdapterMachineName = machineName;
            }

            public string AdapterAssemblyName { get; } = typeof(ServiceTracker<>).Assembly.GetName().Name;
            public string AdapterMachineName { get; }
            public Version AdapterVersion { get; } = typeof(ServiceTracker<>).Assembly.GetName().Version;
            public string Id => nameof(HostEnvironment);
            public void ValidateAdapterEnvironment(List<DbOServiceTracking2> dbOServiceTrackings, AdapterService adapterService, bool disableMachineNameValidation) { }
        }
    }

    /// <summary>
    /// A service started on an <see cref="AdapterServiceHost"/>, held at the top of its loop between steps.
    /// </summary>
    sealed class RunningService<T> : IAsyncDisposable where T : BackgroundService
    {
        readonly SteppingAwaiter<T> awaiter;
        readonly RecordingStateMachine stateMachine;
        readonly TimeSpan stepTimeout;
        bool atGate;

        public RunningService(T service, SteppingAwaiter<T> awaiter, RecordingStateMachine stateMachine, TimeSpan stepTimeout)
        {
            Service = service;
            this.awaiter = awaiter;
            this.stateMachine = stateMachine;
            this.stepTimeout = stepTimeout;
        }

        public T Service { get; }

        /// <summary>
        /// Lets one iteration through and waits until the service is back at the top of its loop, so the iteration's
        /// commit is done. Fails with any exception a service handed the state machine meanwhile, or if the service's
        /// loop ended. The state machine is the services' one, so when several step at once, an exception may be
        /// another's, and each of their steps fails with it.
        /// </summary>
        public async Task StepAsync()
        {
            var handledBefore = stateMachine.HandledExceptions.Count;
            if (atGate == false)
            {
                await ArrivalAsync();
            }
            atGate = false;
            awaiter.Release();
            await ArrivalAsync();
            atGate = true;
            var handled = stateMachine.HandledExceptions.Skip(handledBefore).ToList();
            if (handled.Count > 0)
            {
                throw new InvalidOperationException($"During {typeof(T).Name}'s iteration, the services handed the state machine {handled.Count} exception(s): {string.Join(Environment.NewLine, handled)}", handled[0]);
            }
        }

        async Task ArrivalAsync()
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(stepTimeout);
            var arrival = awaiter.WaitForArrivalAsync(timeout.Token);
            var ended = Service.ExecuteTask ?? Task.CompletedTask;
            if (await Task.WhenAny(arrival, ended) == ended && arrival.IsCompleted == false)
            {
                await ended;
                throw new InvalidOperationException($"{typeof(T).Name}'s loop ended.");
            }
            await arrival;
        }

        public async ValueTask DisposeAsync()
        {
            await Service.StopAsync(CancellationToken.None);
            Service.Dispose();
        }
    }

    /// <summary>
    /// An awaiter that never waits (except for a delay) but at the top of the service's loop, where
    /// <see cref="IBackgroundServiceAwaiter{T}.WaitForPrerequisiteServicesIfNeededAsync"/> is called once an iteration:
    /// there it signals its arrival and waits until <see cref="Release"/> lets one iteration through.
    /// </summary>
    sealed class SteppingAwaiter<T> : IBackgroundServiceAwaiter<T> where T : BackgroundService
    {
        readonly SemaphoreSlim arrivals = new(0);
        readonly SemaphoreSlim releases = new(0);

        public bool ServiceIsPausedForDatabaseMaintenance => false;
        public string ServiceName => typeof(T).Name;

        public void Release() => releases.Release();

        public Task WaitForArrivalAsync(CancellationToken cancellationToken) => arrivals.WaitAsync(cancellationToken);

        public async Task WaitForPrerequisiteServicesIfNeededAsync(List<AdapterService> prerequisiteServices, CancellationToken cancellationToken)
        {
            arrivals.Release();
            await releases.WaitAsync(cancellationToken);
        }

        public Task WaitForConfiguredIntervalAsync(TimeSpan delayTimeSpan, DelayIntervalType intervalType, CancellationToken cancellationToken, Func<bool> endEarlyCondition = null, TimeSpan minimumDelayBeforeEndingEarly = default) => Task.CompletedTask;
        public Task<bool> WaitForConnectivityRestorationIfNeededAsync(CancellationToken cancellationToken) => Task.FromResult(false);
        // A real delay: the callers rely on its length.
        public Task WaitForDelayAsync(TimeSpan delay, string waitDescription, CancellationToken cancellationToken) => Task.Delay(delay, cancellationToken);
        public Task WaitAsPausedDuringDatabaseMaintenanceAsync(Func<Task> startWait, string waitDescription, CancellationToken cancellationToken) => startWait();
        // Runs the call and nothing else: no pause, no hold.
        public async Task<bool> WaitForMyGeotabCallAsync(Func<Task> call, CancellationToken cancellationToken, bool holdAfterFailure = false) { await call(); return false; }
        public Task<TResult> WaitForMyGeotabCallAsync<TResult>(Func<Task<TResult>> call, CancellationToken cancellationToken, bool holdAfterFailure = false) => call();
        public Task WaitForDatabaseMaintenanceCompletionIfNeededAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task WaitForPrerequisiteServiceToProcessEntitiesAsync(AdapterService prerequisiteService, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>
    /// A cacher of the objects the test stages: its next update or initialization takes them as the objects changed in it,
    /// or, for a refresh, as the whole cache; with nothing staged, an update changes nothing and leaves nothing changed.
    /// </summary>
    sealed class StagedObjectCacher<T> : IGenericGeotabObjectCacher<T> where T : Entity
    {
        readonly ConcurrentQueue<(List<T> Objects, bool Refresh)> staged = new();
        List<T> changed = [];

        public DateTime CacheIntervalDailyReferenceStartTimeUTC { get; set; }
        public int CacheRefreshIntervalMinutes { get; set; }
        public int CacheUpdateIntervalMinutes { get; set; }
        public int FeedResultsLimit { get; set; } = IGenericGeotabObjectCacher<T>.DefaultFeedResultsLimit;
        public ConcurrentDictionary<Id, T> GeotabObjectCache { get; } = new();
        public IEnumerable<T> GeotabObjectsChangedInLastUpdate => changed;
        public string Id => nameof(StagedObjectCacher<T>);
        public bool IsInitialized { get; private set; }
        public CacheOperationType LastCacheOperationType { get; set; }
        public long? LastFeedVersion { get; set; }
        public DateTime LastPropagatedToDatabaseTimeUtc { get; set; }
        public DateTime LastRefreshedTimeUTC { get; private set; }
        public DateTime LastUpdatedTimeUTC { get; private set; }
        public bool UseGetFeed { get; set; }
        public bool IsUpdating => false;

        /// <summary>
        /// Stages <paramref name="objects"/> for the next update: changed ones, or with <paramref name="refresh"/> the whole
        /// set, as a refresh reads it.
        /// </summary>
        public void Stage(IEnumerable<T> objects, bool refresh = false) => staged.Enqueue((objects.ToList(), refresh));

        public bool Any() => GeotabObjectCache.IsEmpty == false;

        // The adapter's cacher leaves ZoneStop rules out only when zone stops aren't tracked; the shipped setting tracks
        // them, so it leaves nothing out.
        public bool IsExcludedFromCache(Id id) => false;

        public CacheOperationType GetRequiredCacheOperationType() => staged.TryPeek(out var next) ? (next.Refresh ? CacheOperationType.Refresh : CacheOperationType.Update) : CacheOperationType.None;

        public Task InitializeAsync(CancellationTokenSource cancellationTokenSource, DateTime cacheIntervalDailyReferenceStartTimeUTC, int cacheUpdateIntervalMinutes, int cacheRefreshIntervalMinutes, int feedResultsLimit = IGenericGeotabObjectCacher<T>.DefaultFeedResultsLimit, bool useGetFeed = true)
        {
            IsInitialized = true;
            return UpdateGeotabObjectCacheAsync(cancellationTokenSource);
        }

        // As the adapter's cacher does after an update that completed (this one never fails), every call clears the objects
        // changed in the last update first, so an update that finds nothing staged leaves none to propagate.
        public Task UpdateGeotabObjectCacheAsync(CancellationTokenSource cancellationTokenSource, bool forceUpdate = false)
        {
            changed = [];
            if (staged.TryDequeue(out var next))
            {
                if (next.Refresh)
                {
                    GeotabObjectCache.Clear();
                    LastRefreshedTimeUTC = DateTime.UtcNow;
                }
                foreach (var entity in next.Objects)
                {
                    GeotabObjectCache[entity.Id] = entity;
                }
                changed = next.Objects;
                LastCacheOperationType = next.Refresh ? CacheOperationType.Refresh : CacheOperationType.Update;
                LastUpdatedTimeUTC = DateTime.UtcNow;
            }
            return Task.CompletedTask;
        }

        public Task WaitIfUpdatingAsync() => Task.CompletedTask;
    }

    /// <summary>
    /// A hydrator that returns the entity it's given, or the substitute for none.
    /// </summary>
    sealed class PassThroughHydrator<T>(IGenericGeotabObjectCacher<T> cacher) : IGenericGeotabObjectHydrator<T> where T : Entity
    {
        public IGenericGeotabObjectCacher<T> GenericGeotabObjectCacher => cacher;
        public string Id => nameof(PassThroughHydrator<T>);
        public T HydrateEntity(T entityToHydrate, T noEntitySubstitute) => entityToHydrate ?? noEntitySubstitute;
    }

    /// <summary>
    /// An <see cref="IGeotabDiagnosticFilterer"/> that keeps every entity.
    /// </summary>
    sealed class KeepAllDiagnosticFilterer : IGeotabDiagnosticFilterer
    {
        public string Id => nameof(KeepAllDiagnosticFilterer);
        public Task<List<T>> ApplyDiagnosticFilterAsync<T>(CancellationTokenSource cancellationTokenSource, List<T> entitiesToBeFiltered) where T : Entity => Task.FromResult(entitiesToBeFiltered.ToList());
    }

    /// <summary>
    /// An initialized feeder whose every batch is the next one queued, or none: each batch's entities and the feed version
    /// it reaches.
    /// </summary>
    sealed class QueuedBatchFeeder<T> : IGenericGeotabObjectFeeder<T> where T : class, IEntity
    {
        readonly ConcurrentQueue<(List<T> Entities, long FeedVersion)> queued = new();
        List<T> batch = [];

        public AdapterService AdapterServiceType { get; set; }
        public FeedStartOption ConfiguredFeedStartOption => FeedStartOption.CurrentTime;
        public bool FeedCurrent => false;
        public int FeedPollingIntervalSeconds => 0;
        public ConcurrentDictionary<Id, T> FeedResultData { get; } = new();
        public int FeedResultsLimit => 5000;
        public FeedStartOption FeedStartOption => FeedStartOption.CurrentTime;
        public DateTime FeedStartTimeUtc => DateTime.UtcNow;
        public string Id => nameof(QueuedBatchFeeder<T>);
        public bool IsInitialized => true;
        public DateTime LastFeedRetrievalTimeUtc { get; set; } = DateTime.UtcNow;
        public long? LastFeedVersion { get; set; }

        /// <summary>
        /// Queues a batch of <paramref name="entities"/> that reaches <paramref name="feedVersion"/>.
        /// </summary>
        public void Enqueue(IEnumerable<T> entities, long feedVersion) => queued.Enqueue((entities.ToList(), feedVersion));

        public Task GetFeedDataBatchAsync(CancellationTokenSource cancellationTokenSource)
        {
            FeedResultData.Clear();
            batch = [];
            if (queued.TryDequeue(out var next))
            {
                batch = next.Entities;
                foreach (var entity in batch)
                {
                    FeedResultData[entity.Id] = entity;
                }
                LastFeedVersion = next.FeedVersion;
            }
            LastFeedRetrievalTimeUtc = DateTime.UtcNow;
            return Task.CompletedTask;
        }

        public List<T> GetFeedResultDataValuesList() => batch.ToList();
        public Task InitializeAsync(CancellationTokenSource cancellationTokenSource, int feedPollingIntervalSeconds, int feedResultsLimit, long? lastFeedVersion) => Task.CompletedTask;
        public void Rollback(long? lastProcessedFeedVersion) => LastFeedVersion = lastProcessedFeedVersion;
    }
}
