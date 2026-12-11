using IS74Wifi.Core;

namespace IS74Wifi.App;

internal sealed class ApplicationRuntime : IDisposable
{
    private const string DefaultTelemetryEndpoint =
        "https://script.google.com/macros/s/AKfycbx0vUU3ypA1q_Mehd7e3r4Ker3XHOsYuc1stSucHecBqy6wzlsHBFA_48kJYmdntXwlKg/exec";

    private readonly HttpClient apiHttp;
    private readonly HttpClient portalHttp;
    private readonly HttpClient internetHttp;
    private readonly HttpClient speedTestHttp;
    private readonly HttpClient? telemetryHttp;

    private ApplicationRuntime(
        AppPaths paths,
        JsonFileStore json,
        AppSettings settings,
        DiagnosticLogger logger,
        DpapiSecretStore secrets,
        DeviceIdentityStore deviceIdentity,
        SessionMetadataStore session,
        RuntimeStateStore runtimeState,
        AuthorizationStateManager authorizationState,
        Is74ApiClient api,
        InternetConnectivityProbe internet,
        AuthorizationFlow authorization,
        AgentService agent,
        WindowsAutostartService autostart,
        LocalStateMaintenance maintenance,
        TelemetryQueue telemetryQueue,
        RegistrationTelemetryRecorder registrationTelemetry,
        TelemetryUploader telemetryUploader,
        CampusSpeedToolsService campusSpeedTools,
        PathAuthorizationStateStore pathState,
        NetworkPathDiagnosticsService networkPathDiagnostics,
        ManualAuthorizationPathSelector manualAuthorizationPathSelector,
        IPathAuthorizationRunner pathAuthorization,
        HttpClient apiHttp,
        HttpClient portalHttp,
        HttpClient internetHttp,
        HttpClient speedTestHttp,
        HttpClient? telemetryHttp)
    {
        Paths = paths;
        Json = json;
        Settings = settings;
        Logger = logger;
        Secrets = secrets;
        DeviceIdentity = deviceIdentity;
        Session = session;
        RuntimeState = runtimeState;
        AuthorizationState = authorizationState;
        Api = api;
        Internet = internet;
        Authorization = authorization;
        Agent = agent;
        Autostart = autostart;
        Maintenance = maintenance;
        TelemetryQueue = telemetryQueue;
        RegistrationTelemetry = registrationTelemetry;
        TelemetryUploader = telemetryUploader;
        CampusSpeedTools = campusSpeedTools;
        PathState = pathState;
        NetworkPathDiagnostics = networkPathDiagnostics;
        ManualAuthorizationPathSelector = manualAuthorizationPathSelector;
        PathAuthorization = pathAuthorization;
        this.apiHttp = apiHttp;
        this.portalHttp = portalHttp;
        this.internetHttp = internetHttp;
        this.speedTestHttp = speedTestHttp;
        this.telemetryHttp = telemetryHttp;
    }

    public AppPaths Paths { get; }
    public JsonFileStore Json { get; }
    public AppSettings Settings { get; }
    public DiagnosticLogger Logger { get; }
    public DpapiSecretStore Secrets { get; }
    public DeviceIdentityStore DeviceIdentity { get; }
    public SessionMetadataStore Session { get; }
    public RuntimeStateStore RuntimeState { get; }
    public AuthorizationStateManager AuthorizationState { get; }
    public Is74ApiClient Api { get; }
    public InternetConnectivityProbe Internet { get; }
    public AuthorizationFlow Authorization { get; }
    public AgentService Agent { get; }
    public WindowsAutostartService Autostart { get; }
    public LocalStateMaintenance Maintenance { get; }
    public TelemetryQueue TelemetryQueue { get; }
    public RegistrationTelemetryRecorder RegistrationTelemetry { get; }
    public TelemetryUploader TelemetryUploader { get; }
    public CampusSpeedToolsService CampusSpeedTools { get; }
    public PathAuthorizationStateStore PathState { get; }
    public NetworkPathDiagnosticsService NetworkPathDiagnostics { get; }
    public ManualAuthorizationPathSelector ManualAuthorizationPathSelector { get; }
    public IPathAuthorizationRunner PathAuthorization { get; }
    public PathAddressBook PathAddresses { get; private set; } = null!;

    public static ApplicationRuntime Create(string appVersion = "dev")
    {
        var paths = new AppPaths();
        var json = new JsonFileStore();
        var settingsStore = new SettingsStore(paths, json);
        var settings = settingsStore.Load();
        var logger = new DiagnosticLogger(paths);
        var secrets = new DpapiSecretStore(paths);
        var deviceIdentity = new DeviceIdentityStore(paths);
        var session = new SessionMetadataStore(paths, json);
        var runtimeState = new RuntimeStateStore(paths, json);
        var authorizationState = new AuthorizationStateManager(runtimeState, settings);
        var pathAddresses = new PathAddressBook(paths, json, logger);
        IReadOnlyList<PhysicalAdapter> EnumerateAuthorizationAdapters() => PhysicalAdapterSelection.Enumerate()
            .Where(adapter => adapter.HardwareInterface == true && !adapter.LooksVirtual &&
                settings.AuthorizationConnections!.Allows(NetworkPathSnapshot.FromAdapter(adapter), settings.ConnectionSelectionPending)).ToArray();

        // Direct authorization never uses the system VPN route or VPN DNS. The
        // selection never silently expands to other adapters or the system route.
        var direct = new DirectNetworkConnector(EnumerateAuthorizationAdapters, preferredAdapterId: null,
                addressLookup: pathAddresses.ResolveAsync,
                connected: pathAddresses.RememberConnected);
        var apiHttp = HttpClientProfiles.CreateApiClient(direct);
        var portalHttp = HttpClientProfiles.CreatePortalClient(direct);
        var internetHttp = HttpClientProfiles.CreateInternetProbeClient(direct);
        var speedTestHttp = HttpClientProfiles.CreateSpeedTestClient();
        var api = new Is74ApiClient(new HttpTransport(apiHttp, logger));
        var portal = new CaptivePortalClient(new HttpTransport(portalHttp, logger));
        var internet = new InternetConnectivityProbe(new HttpTransport(internetHttp, logger));
        var wifi = new WindowsWifiEnvironment();
        var polling = new PushPollingEngine(api);

        // Authorization telemetry is opt-in and local-first. When allowed, the
        // critical path only mutates in-memory trace state; durable queue writes
        // happen after RunAsync returns.
        var telemetryIdentity = new TelemetryIdentityStore(paths);
        var telemetryInstallId = telemetryIdentity.GetOrCreate();
        var telemetryQueue = new TelemetryQueue(paths);
        bool AnonymousStatisticsAllowed() =>
            settingsStore.Load().AnonymousStatisticsConsent == AnonymousStatisticsConsent.Allowed;
        var telemetryRecorder = settings.AnonymousStatisticsConsent == AnonymousStatisticsConsent.Allowed
            ? new AuthorizationTelemetryRecorder(telemetryInstallId, telemetryQueue, appVersion)
            : null;
        var pathTelemetryRecorder = settings.AnonymousStatisticsConsent == AnonymousStatisticsConsent.Allowed
            ? new NetworkPathTelemetryRecorder(telemetryInstallId, telemetryQueue, appVersion)
            : null;
        var registrationTelemetry = new RegistrationTelemetryRecorder(
            telemetryInstallId,
            telemetryQueue,
            appVersion,
            AnonymousStatisticsAllowed);

        var telemetryEndpoint = ResolveTelemetryEndpoint(settings);
        HttpClient? telemetryHttp = null;
        TelemetryClient? telemetryClient = null;
        if (telemetryEndpoint is not null)
        {
            telemetryHttp = HttpClientProfiles.CreateTelemetryClient();
            telemetryClient = new TelemetryClient(telemetryHttp, telemetryEndpoint, logger);
        }
        var telemetryUploader = new TelemetryUploader(
            telemetryQueue,
            new TelemetryUploadStateStore(paths, json),
            telemetryClient,
            settings,
            logger,
            AnonymousStatisticsAllowed,
            uploaderVersion: appVersion);
        var campusSpeedTools = new CampusSpeedToolsService(
            new Is74SpeedTestProvider(speedTestHttp),
            telemetryClient,
            telemetryQueue,
            telemetryInstallId,
            appVersion,
            settings.InteractiveBackendTimeoutMilliseconds,
            AnonymousStatisticsAllowed);

        var authorization = new AuthorizationFlow(
            api,
            portal,
            internet,
            wifi,
            polling,
            authorizationState,
            logger,
            telemetry: telemetryRecorder,
            // Raw interface DNS can time out under VPN before the address-only
            // system fallback succeeds. No stepOne budget is spent at baseline.
            options: new AuthorizationFlowOptions
            {
                BaselineTimeout = direct is null ? TimeSpan.FromSeconds(3) : TimeSpan.FromSeconds(5)
            },
            ignoreNetworkCheck: settings.IgnoreNetworkCheck,
            preStepNetworkCheck: direct is null ? null :
                token => direct.CanReachPortalAsync(TimeSpan.FromSeconds(4), token));

        var notifications = new WindowsNotificationService(settingsStore, logger);
        var pathState = new PathAuthorizationStateStore(paths, json, runtimeState);
        var pathEnumerator = new NetworkPathEnumerator(selection: settings.AuthorizationConnections, selectionPending: settings.ConnectionSelectionPending);
        var pathProbe = new NetworkPathProbe(pathAddresses, logger);
        var preferredPath = new PreferredNetworkPathResolver();
        var pathAuthorization = new PathAuthorizationRunner(
            pathState,
            settings,
            logger,
            pathAddresses,
            telemetryRecorder);
        var networkPathDiagnostics = new NetworkPathDiagnosticsService(
            pathEnumerator.EnumerateAutomaticCandidates,
            pathState,
            pathProbe,
            preferredPath,
            logger);
        var manualAuthorizationPathSelector = new ManualAuthorizationPathSelector(
            pathEnumerator.EnumerateAutomaticCandidates,
            preferredPath);
        var pathAwareAgent = new PathAwareAgentCoordinator(
            secrets.Load,
            deviceIdentity.GetOrCreate,
            pathEnumerator.EnumerateAutomaticCandidates,
            pathState,
            pathProbe,
            pathAuthorization,
            settings,
            logger,
            notifications: notifications,
            preferredPathResolver: preferredPath,
            telemetry: pathTelemetryRecorder,
            isVpnActive: NetworkVpnDetector.IsActive,
            readConnectivityLevels: WindowsNetworkConnectivity.ReadAdapterLevels,
            dhcpRecovery: settings.ConnectionSelectionPending ? null : new DhcpRecoveryCoordinator(
                pathEnumerator.EnumerateAutomaticCandidates,
                path => WindowsDhcpRenewal.Renew(path, pathEnumerator.EnumerateAutomaticCandidates), logger));
        var agent = new AgentService(
            secrets,
            deviceIdentity,
            authorizationState,
            authorization,
            internet,
            wifi,
            settings,
            logger,
            notifications: notifications,
            pathAware: pathAwareAgent);

        return new ApplicationRuntime(
            paths,
            json,
            settings,
            logger,
            secrets,
            deviceIdentity,
            session,
            runtimeState,
            authorizationState,
            api,
            internet,
            authorization,
            agent,
            new WindowsAutostartService(),
            new LocalStateMaintenance(paths),
            telemetryQueue,
            registrationTelemetry,
            telemetryUploader,
            campusSpeedTools,
            pathState,
            networkPathDiagnostics,
            manualAuthorizationPathSelector,
            pathAuthorization,
            apiHttp,
            portalHttp,
            internetHttp,
            speedTestHttp,
            telemetryHttp) { PathAddresses = pathAddresses };
    }

    internal static Uri ResolveTelemetryEndpoint(AppSettings settings)
    {
        var configured = Environment.GetEnvironmentVariable("IS74W_TELEMETRY_URL");
        if (string.IsNullOrWhiteSpace(configured))
        {
            configured = settings.TelemetryEndpoint;
        }

        if (string.IsNullOrWhiteSpace(configured))
        {
            configured = DefaultTelemetryEndpoint;
        }

        return Uri.TryCreate(configured, UriKind.Absolute, out var endpoint) &&
               endpoint.Scheme == Uri.UriSchemeHttps
            ? endpoint
            : new Uri(DefaultTelemetryEndpoint, UriKind.Absolute);
    }

    public void Dispose()
    {
        apiHttp.Dispose();
        portalHttp.Dispose();
        internetHttp.Dispose();
        speedTestHttp.Dispose();
        telemetryHttp?.Dispose();
    }
}
