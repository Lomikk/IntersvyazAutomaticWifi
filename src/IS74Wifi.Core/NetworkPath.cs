using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace IS74Wifi.Core;

public sealed record NetworkPathIdentity(
    string AdapterId,
    NetworkInterfaceType InterfaceType,
    string NetworkDiscriminator);

/// <summary>
/// Read-only view of one locally observable network path. It intentionally stops
/// at the first gateway: an upstream device/NAT after that gateway is not visible
/// and must not be guessed.
/// </summary>
public sealed record NetworkPathSnapshot(
    string AdapterId,
    string Name,
    NetworkInterfaceType InterfaceType,
    bool IsUp,
    int InterfaceIndex,
    IPAddress? SourceIPv4,
    IPAddress? GatewayIPv4,
    IReadOnlyList<IPAddress> DnsServers,
    string? Ssid,
    bool LooksVirtual,
    bool? HardwareInterface = null,
    bool? ConnectorPresent = null,
    bool? DhcpEnabled = null)
{
    public bool IsWifi => InterfaceType == NetworkInterfaceType.Wireless80211;
    public bool IsPhysicalCandidate =>
        !LooksVirtual &&
        InterfaceType is NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet or
            NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT or
            NetworkInterfaceType.FastEthernetFx;

    public bool IsAutomaticAuthorizationCandidate =>
        IsPhysicalCandidate && HardwareInterface == true;

    public bool CanProbe => IsPhysicalCandidate && IsUp && InterfaceIndex > 0 && SourceIPv4 is not null;
    public bool CanAutomaticallyAuthorize => IsAutomaticAuthorizationCandidate && CanProbe &&
        IsUsableAuthorizationAddress(SourceIPv4);

    public bool WaitingForIPv4 => IsAutomaticAuthorizationCandidate && IsUp && InterfaceIndex > 0 &&
        !IsUsableAuthorizationAddress(SourceIPv4);
    public bool NeedsDhcpRecovery => WaitingForIPv4 && IsWifi && DhcpEnabled == true &&
        AuthorizationConnectionSelection.IsValidSsid(Ssid);

    internal static bool IsUsableAuthorizationAddress(IPAddress? address)
    {
        if (address is null || address.AddressFamily != AddressFamily.InterNetwork ||
            address.Equals(IPAddress.Any) || IPAddress.IsLoopback(address)) return false;
        var bytes = address.GetAddressBytes();
        return !(bytes[0] == 169 && bytes[1] == 254);
    }

    public NetworkPathIdentity Identity => new(
        AdapterId,
        InterfaceType,
        CreateNetworkDiscriminator(IsWifi, Ssid, GatewayIPv4));

    public bool HasSameTransportBinding(NetworkPathSnapshot other) =>
        other is not null &&
        string.Equals(AdapterId, other.AdapterId, StringComparison.OrdinalIgnoreCase) &&
        InterfaceType == other.InterfaceType &&
        IsUp && other.IsUp &&
        InterfaceIndex == other.InterfaceIndex &&
        Equals(SourceIPv4, other.SourceIPv4) &&
        Equals(GatewayIPv4, other.GatewayIPv4) &&
        (!IsWifi || string.Equals(Ssid, other.Ssid, StringComparison.Ordinal));

    internal PhysicalAdapter ToPhysicalAdapter()
    {
        if (!IsPhysicalCandidate)
        {
            throw new DirectNetworkUnavailableException("Сетевой путь не является физическим кандидатом для прямой авторизации.");
        }

        return new PhysicalAdapter(
            AdapterId,
            Name,
            InterfaceType,
            IsUp,
            InterfaceIndex,
            SourceIPv4,
            DnsServers,
            GatewayIPv4 is not null,
            Ssid,
            LooksVirtual)
        {
            GatewayIPv4 = GatewayIPv4,
            HardwareInterface = HardwareInterface,
            ConnectorPresent = ConnectorPresent,
            DhcpEnabled = DhcpEnabled
        };
    }

    public static NetworkPathSnapshot FromAdapter(PhysicalAdapter adapter) => new(
        adapter.Id,
        adapter.Name,
        adapter.Type,
        adapter.IsUp,
        adapter.IPv4Index,
        adapter.SourceIPv4,
        adapter.GatewayIPv4,
        adapter.DnsServers,
        adapter.Ssid,
        adapter.LooksVirtual,
        adapter.HardwareInterface,
        adapter.ConnectorPresent,
        adapter.DhcpEnabled);

    internal static string CreateNetworkDiscriminator(bool isWifi, string? ssid, IPAddress? gateway)
    {
        if (isWifi && !string.IsNullOrWhiteSpace(ssid))
        {
            return "ssid:" + ssid.Trim().ToUpperInvariant();
        }

        if (gateway is not null)
        {
            return "gateway:" + gateway;
        }

        // Unknown is intentionally conservative: a later known SSID/gateway creates
        // a different identity and therefore forces a fresh probe rather than reusing
        // state from a network that merely happened to use the same adapter.
        return "network:unknown";
    }
}

public sealed class NetworkPathEnumerator(Func<IReadOnlyList<PhysicalAdapter>>? enumerate = null,
    AuthorizationConnectionSelection? selection = null,
    bool selectionPending = false)
{
    private readonly Func<IReadOnlyList<PhysicalAdapter>> enumerateAdapters =
        enumerate ?? PhysicalAdapterSelection.Enumerate;

    public IReadOnlyList<NetworkPathSnapshot> EnumerateAll() =>
        enumerateAdapters().Select(NetworkPathSnapshot.FromAdapter).ToArray();

    public IReadOnlyList<NetworkPathSnapshot> EnumeratePhysical() =>
        EnumerateAll().Where(path => path.IsPhysicalCandidate).ToArray();

    public IReadOnlyList<NetworkPathSnapshot> EnumerateAutomaticCandidates() =>
        EnumerateAll().Where(path => path.IsAutomaticAuthorizationCandidate &&
            (selection ?? new AuthorizationConnectionSelection()).Allows(path, selectionPending)).ToArray();
}

public sealed record SystemRouteSnapshot(
    IPAddress RemoteAddress,
    IPAddress? SourceAddress,
    NetworkPathSnapshot? LocalPath);

/// <summary>
/// Diagnoses the route Windows would select for a concrete IPv4 destination.
/// UDP Connect performs only local route selection; no datagram is sent.
/// </summary>
public sealed class SystemNetworkRouteResolver(Func<IPAddress, IPAddress?>? resolveSource = null)
{
    private readonly Func<IPAddress, IPAddress?> sourceResolver = resolveSource ?? ResolveSourceAddress;

    public SystemRouteSnapshot Resolve(
        IPAddress remoteAddress,
        IReadOnlyList<NetworkPathSnapshot> knownPaths)
    {
        ArgumentNullException.ThrowIfNull(remoteAddress);
        ArgumentNullException.ThrowIfNull(knownPaths);

        if (remoteAddress.AddressFamily != AddressFamily.InterNetwork)
        {
            throw new ArgumentException("Диагностика сетевого пути поддерживает только IPv4.", nameof(remoteAddress));
        }

        var source = sourceResolver(remoteAddress);
        var path = source is null
            ? null
            : knownPaths.FirstOrDefault(candidate => candidate.SourceIPv4?.Equals(source) == true);
        return new SystemRouteSnapshot(remoteAddress, source, path);
    }

    private static IPAddress? ResolveSourceAddress(IPAddress remoteAddress)
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Connect(new IPEndPoint(remoteAddress, 9));
            return (socket.LocalEndPoint as IPEndPoint)?.Address;
        }
        catch (SocketException)
        {
            return null;
        }
    }
}

public enum NetworkPathProbeStatus
{
    Internet,
    Captive,
    Unreachable,
    Ambiguous
}

public sealed record NetworkPathProbeResult(
    NetworkPathIdentity Identity,
    NetworkPathProbeStatus Status,
    InternetProbeResult InternetProbe);

/// <summary>
/// Safe read-only probe for one explicit physical path. It never calls stepOne or
/// stepTwo and never falls back to a VPN/system TCP route.
/// </summary>
public sealed class NetworkPathProbe
{
    private readonly Func<NetworkPathSnapshot, TimeSpan, CancellationToken, Task<InternetProbeResult>> probe;
    private readonly DiagnosticLogger? logger;
    private static long sequence;

    public NetworkPathProbe(PathAddressBook addresses, DiagnosticLogger? logger = null)
    {
        this.logger = logger;
        probe = (path, timeout, token) => ProbeBoundAsync(addresses, path, timeout, token, logger);
    }

    public NetworkPathProbe(Func<NetworkPathSnapshot, TimeSpan, CancellationToken, Task<InternetProbeResult>> probeOverride,
        DiagnosticLogger? logger = null)
    {
        this.logger = logger;
        probe = probeOverride ?? throw new ArgumentNullException(nameof(probeOverride));
    }

    public async Task<NetworkPathProbeResult> ProbeAsync(
        NetworkPathSnapshot path,
        TimeSpan timeout,
        CancellationToken cancellationToken = default,
        string reason = "unspecified")
    {
        ArgumentNullException.ThrowIfNull(path);
        var id = Interlocked.Increment(ref sequence);
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        logger?.Write(DiagnosticLevel.Info,
            $"network.probe start id={id} reason={reason} adapter={path.AdapterId} ifIndex={path.InterfaceIndex} source-ip={path.SourceIPv4} gateway={path.GatewayIPv4} endpoint=online.susu.ru budget-ms={timeout.TotalMilliseconds:F0}");
        try
        {
            if (!path.IsPhysicalCandidate)
            {
                throw new DirectNetworkUnavailableException("VPN/виртуальный интерфейс не является путем captive-авторизации.");
            }
            if (!path.CanProbe)
            {
                var unavailable = new NetworkPathProbeResult(
                    path.Identity,
                    NetworkPathProbeStatus.Unreachable,
                    new InternetProbeResult(
                        Online: false,
                        HttpResponseReceived: false,
                        StatusCode: null,
                        Body: null,
                        FailureKind: TransportFailureKind.DirectRouteUnavailable,
                        Elapsed: TimeSpan.Zero));
                LogResult(unavailable);
                return unavailable;
            }

            var result = await probe(path, timeout, cancellationToken).ConfigureAwait(false);

            var observed = new NetworkPathProbeResult(path.Identity, Classify(result), result);
            LogResult(observed);
            return observed;
        }
        catch (Exception ex)
        {
            logger?.Write(DiagnosticLevel.Warn,
                $"network.probe aborted id={id} error={ex.GetType().Name} elapsed-ms={elapsed.Elapsed.TotalMilliseconds:F0}");
            throw;
        }

        void LogResult(NetworkPathProbeResult value) => logger?.Write(DiagnosticLevel.Info,
            $"network.probe result id={id} status={value.Status} failure={value.InternetProbe.FailureKind} http-status={(int?)value.InternetProbe.StatusCode} elapsed-ms={elapsed.Elapsed.TotalMilliseconds:F0} transport-ms={value.InternetProbe.Elapsed.TotalMilliseconds:F0}");
    }

    public static NetworkPathProbeStatus Classify(InternetProbeResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.Online)
        {
            return NetworkPathProbeStatus.Internet;
        }
        if (!result.HttpResponseReceived)
        {
            return NetworkPathProbeStatus.Unreachable;
        }
        if (result.StatusCode == HttpStatusCode.OK)
        {
            return NetworkPathProbeStatus.Captive;
        }
        return NetworkPathProbeStatus.Ambiguous;
    }

    private static async Task<InternetProbeResult> ProbeBoundAsync(
        PathAddressBook addresses,
        NetworkPathSnapshot path,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        DiagnosticLogger? logger)
    {
        var connector = addresses.CreateConnector(path, logger);
        using var http = HttpClientProfiles.CreateInternetProbeClient(connector);
        return await new InternetConnectivityProbe(new HttpTransport(http))
            .ProbeAsync(timeout, cancellationToken)
            .ConfigureAwait(false);
    }
}
